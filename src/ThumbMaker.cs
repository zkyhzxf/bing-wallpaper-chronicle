using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;

namespace BingWallpaperLite
{
    /// <summary>
    /// 照片墙缩略图发生器。
    ///
    /// 原来每张卡各起一个 ThreadPool 任务：一页 120 张实测 4.4–6.4 秒，还会和下载、
    /// 脚本调用抢同一个线程池。这里改成固定 N 条后台线程 + 去重队列：
    /// 实测并发 4 以后就没收益（瓶颈是磁盘），8 条既跑满又不会把内存冲爆。
    ///
    /// 解码优先走 WIC 的 DecodePixelWidth（只按 320 宽解），实测 45 ms/张，是 GDI+
    /// 全尺寸解码 100 ms 的 2.2 倍；运行环境缺 WPF 程序集或个别图解不开时自动退回
    /// GDI+，功能不降级只降速。
    /// </summary>
    internal static class ThumbMaker
    {
        internal const int ThumbW = 320;
        internal const int ThumbH = 180;

        /// <summary>并发档：实测 4 之后饱和，上限 8 是为了一批 4K 大图别把内存冲垮。</summary>
        private static readonly int Workers = Math.Max(2, Math.Min(8, Environment.ProcessorCount));

        private static readonly ConcurrentQueue<Job> queue = new ConcurrentQueue<Job>();
        private static readonly HashSet<string> queued = new HashSet<string>();
        private static readonly object queuedLock = new object();
        private static readonly Semaphore sem = new Semaphore(0, int.MaxValue);
        private static readonly object startLock = new object();
        private static bool started = false;

        private static volatile bool stopping = false;
        /// <summary>WIC 不可用（缺程序集）。一旦置位，后面全部走 GDI+，不再反复试。</summary>
        private static volatile bool wicBroken = false;
        private static int doneCount = 0;
        private static int failCount = 0;
        private static int totalCount = 0;

        internal sealed class Job
        {
            public string Date8;
            public string Source;
            public Action<string> OnDone;
        }

        /// <summary>WIC 是否还在用（自检与状态栏用）。</summary>
        internal static bool WicAvailable { get { return !wicBroken; } }
        internal static int Done { get { return doneCount; } }
        internal static int Failed { get { return failCount; } }
        internal static int Total { get { return totalCount; } }
        internal static int Pending { get { lock (queuedLock) { return queued.Count; } } }

        private static void Start()
        {
            if (started) { return; }
            lock (startLock)
            {
                if (started) { return; }
                started = true;
                for (int i = 0; i < Workers; i++)
                {
                    Thread t = new Thread(Loop);
                    t.IsBackground = true;
                    t.Priority = ThreadPriority.BelowNormal;
                    t.Name = "wall-thumb-" + i;
                    try { t.Start(); } catch { }
                }
            }
        }

        private static void Loop()
        {
            while (!stopping)
            {
                if (!sem.WaitOne(400)) { continue; }
                Job job;
                if (!queue.TryDequeue(out job)) { continue; }
                string made = null;
                try { made = Make(job.Source, job.Date8); } catch { }
                if (made == null) { Interlocked.Increment(ref failCount); }
                Interlocked.Increment(ref doneCount);
                lock (queuedLock) { queued.Remove(job.Date8); }
                if (job.OnDone != null) { try { job.OnDone(made); } catch { } }
            }
        }

        /// <summary>排一张。同一日期已在队列里就跳过（翻页来回切不会重复排）。</summary>
        internal static void Enqueue(string d8, string src, Action<string> onDone)
        {
            if (string.IsNullOrEmpty(d8) || string.IsNullOrEmpty(src)) { return; }
            Start();
            lock (queuedLock)
            {
                if (queued.Contains(d8)) { return; }
                queued.Add(d8);
            }
            Job job = new Job();
            job.Date8 = d8;
            job.Source = src;
            job.OnDone = onDone;
            queue.Enqueue(job);
            Interlocked.Increment(ref totalCount);
            try { sem.Release(); } catch { }
        }

        /// <summary>
        /// 批量预热：跳过已存在且不比源图旧的缩略图。返回实际排进队列的张数。
        /// 6341 张的图库：GDI+ 约 254 秒，WIC 约 115 秒（8 并发实测吞吐外推）。
        /// </summary>
        internal static int Preload(List<KeyValuePair<string, string>> items)
        {
            if (items == null || items.Count == 0) { return 0; }
            Start();
            int added = 0;
            string dir = Program.ThumbsDirPath;
            foreach (KeyValuePair<string, string> kv in items)
            {
                if (string.IsNullOrEmpty(kv.Key) || string.IsNullOrEmpty(kv.Value)) { continue; }
                string dest = Path.Combine(dir, kv.Key + ".jpg");
                try
                {
                    if (File.Exists(dest) && File.GetLastWriteTimeUtc(dest) >= File.GetLastWriteTimeUtc(kv.Value))
                    {
                        continue;
                    }
                }
                catch { }
                int before = Total;
                Enqueue(kv.Key, kv.Value, null);
                if (Total > before) { added++; }
            }
            return added;
        }

        /// <summary>等队列跑空（预生成命令用它串行收尾）。</summary>
        internal static bool WaitIdle(int timeoutMs)
        {
            DateTime deadline = DateTime.Now.AddMilliseconds(timeoutMs);
            while (DateTime.Now < deadline)
            {
                if (Pending == 0) { return true; }
                Thread.Sleep(120);
            }
            return Pending == 0;
        }

        internal static void Stop() { stopping = true; }

        /// <summary>生成一张，返回缩略图路径；失败返回 null。</summary>
        internal static string Make(string src, string d8)
        {
            if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(d8)) { return null; }
            string dir = Program.ThumbsDirPath;
            string dest = Path.Combine(dir, d8 + ".jpg");
            try
            {
                if (!Directory.Exists(dir)) { Directory.CreateDirectory(dir); }
                if (!wicBroken && MakeWic(src, dest)) { return dest; }
                return MakeGdi(src, dest);
            }
            catch { return null; }
        }

        /// <summary>WIC 缩放解码：只解 320 宽，宽度方向按 JPEG 的 DCT 比例跳采样。</summary>
        private static bool MakeWic(string src, string dest)
        {
            string tmp = dest + ".part";
            try
            {
                System.Windows.Media.Imaging.BitmapImage bi = new System.Windows.Media.Imaging.BitmapImage();
                bi.BeginInit();
                bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bi.DecodePixelWidth = ThumbW;
                bi.UriSource = new Uri(src);
                bi.EndInit();
                bi.Freeze();

                System.Windows.Media.Imaging.JpegBitmapEncoder enc = new System.Windows.Media.Imaging.JpegBitmapEncoder();
                enc.QualityLevel = 85;
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bi));
                using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    enc.Save(fs);
                }
                return Promote(tmp, dest);
            }
            catch (FileNotFoundException) { wicBroken = true; Clean(tmp); return false; }
            catch (FileLoadException) { wicBroken = true; Clean(tmp); return false; }
            catch (DllNotFoundException) { wicBroken = true; Clean(tmp); return false; }
            catch (TypeLoadException) { wicBroken = true; Clean(tmp); return false; }
            catch (TypeInitializationException) { wicBroken = true; Clean(tmp); return false; }
            catch (Exception) { Clean(tmp); return false; }
        }

        /// <summary>GDI+ 全尺寸解码再缩：WIC 不可用或个别图解不开时兜底。</summary>
        private static string MakeGdi(string src, string dest)
        {
            string tmp = dest + ".part";
            try
            {
                byte[] bytes = File.ReadAllBytes(src);
                using (MemoryStream ms = new MemoryStream(bytes))
                using (Image image = Image.FromStream(ms))
                using (Bitmap bmp = new Bitmap(ThumbW, ThumbH))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(image, 0, 0, ThumbW, ThumbH);
                    }
                    bmp.Save(tmp, ImageFormat.Jpeg);
                }
                return Promote(tmp, dest) ? dest : null;
            }
            catch { Clean(tmp); return null; }
        }

        /// <summary>先写 .part 再落位：避免加载侧读到半张图。</summary>
        private static bool Promote(string tmp, string dest)
        {
            try
            {
                if (File.Exists(dest)) { try { File.Delete(dest); } catch { } }
                File.Move(tmp, dest);
                return true;
            }
            catch { Clean(tmp); return false; }
        }

        private static void Clean(string path)
        {
            try { if (File.Exists(path)) { File.Delete(path); } } catch { }
        }

        /// <summary>自检：本机 WIC 能不能用（不放日志，返回给调用方）。</summary>
        internal static string SelfCheck()
        {
            return "workers=" + Workers + " wic=" + (wicBroken ? "off" : "on")
                 + " done=" + doneCount + " failed=" + failCount + " queued=" + Pending;
        }
    }
}
