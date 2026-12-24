// Per-process loudness meter (ITU-R BS.1770 K-weighting) using Windows process loopback (Windows 10 2004+).
// We open a process-loopback stream for one app, receive its raw samples and K-weight them with the two
// BS.1770 biquads. LevelDb is the loudness of the last ~100 ms in LUFS (−0.691 + 10·log10 Σ channel mean²),
// floored at −60, or plain RMS dBFS in "rms" mode.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace SoundBalancer
{
    /// <summary>Turns interleaved samples into K-weighted block energies (Σ channel mean²). Pure math, no I/O.</summary>
    class KWeightedMeter
    {
        public const int SampleRate = 48000, BlockFrames = 2400;    // 50 ms blocks
        readonly int channels, block;
        readonly bool weighted;
        readonly double b10, b11, b12, a11, a12, a21, a22;
        readonly double[] s1x1, s1x2, s1y1, s1y2, s2x1, s2x2, s2y1, s2y2, sums;
        int filled;

        public KWeightedMeter(int channels = 2, int block = BlockFrames, int fs = SampleRate, bool weighted = true)
        {
            this.channels = channels;
            this.block = block;
            this.weighted = weighted;
            // stage 1: high shelf (+4 dB above ~1.7 kHz), stage 2: high-pass (~38 Hz) — BS.1770-4 for any fs
            double G = 3.999843853973347, f0 = 1681.974450955533, Q = 0.7071752369554196;
            double K = Math.Tan(Math.PI * f0 / fs);
            double Vh = Math.Pow(10, G / 20.0);
            double Vb = Math.Pow(Vh, 0.4996667741545416);
            double a0 = 1.0 + K / Q + K * K;
            b10 = (Vh + Vb * K / Q + K * K) / a0;
            b11 = 2.0 * (K * K - Vh) / a0;
            b12 = (Vh - Vb * K / Q + K * K) / a0;
            a11 = 2.0 * (K * K - 1.0) / a0;
            a12 = (1.0 - K / Q + K * K) / a0;
            f0 = 38.13547087602444;
            Q = 0.5003270373238773;
            K = Math.Tan(Math.PI * f0 / fs);
            a0 = 1.0 + K / Q + K * K;
            a21 = 2.0 * (K * K - 1.0) / a0;
            a22 = (1.0 - K / Q + K * K) / a0;
            s1x1 = new double[channels]; s1x2 = new double[channels]; s1y1 = new double[channels]; s1y2 = new double[channels];
            s2x1 = new double[channels]; s2x2 = new double[channels]; s2y1 = new double[channels]; s2y2 = new double[channels];
            sums = new double[channels];
        }

        /// <summary>frames interleaved samples (−1…1). Completed block energies are appended to output.</summary>
        public void Feed(float[] samples, int frames, List<double> output)
        {
            for (int f = 0; f < frames; f++)
            {
                for (int c = 0; c < channels; c++)
                {
                    double x = samples[f * channels + c];
                    double y = x;
                    if (weighted)
                    {
                        double y1 = b10 * x + b11 * s1x1[c] + b12 * s1x2[c] - a11 * s1y1[c] - a12 * s1y2[c];
                        s1x2[c] = s1x1[c]; s1x1[c] = x; s1y2[c] = s1y1[c]; s1y1[c] = y1;
                        double y2 = y1 - 2.0 * s2x1[c] + s2x2[c] - a21 * s2y1[c] - a22 * s2y2[c];
                        s2x2[c] = s2x1[c]; s2x1[c] = y1; s2y2[c] = s2y1[c]; s2y1[c] = y2;
                        y = y2;
                    }
                    sums[c] += y * y;
                }
                if (++filled >= block) EndBlock(output);
            }
        }

        void EndBlock(List<double> output)
        {
            double energy = 0;
            for (int c = 0; c < channels; c++) { energy += sums[c] / block; sums[c] = 0; }
            output.Add(energy);
            filled = 0;
            // After a sound stops, the filters ring down through denormal numbers, which are very slow to compute
            // (seconds of wasted CPU after every sound). Far below hearing they are simply set to rest.
            for (int c = 0; c < channels; c++)
            {
                if (Math.Abs(s1x1[c]) + Math.Abs(s1x2[c]) + Math.Abs(s1y1[c]) + Math.Abs(s1y2[c]) +
                    Math.Abs(s2x1[c]) + Math.Abs(s2x2[c]) + Math.Abs(s2y1[c]) + Math.Abs(s2y2[c]) < 1e-20)
                    s1x1[c] = s1x2[c] = s1y1[c] = s1y2[c] = s2x1[c] = s2x2[c] = s2y1[c] = s2y2[c] = 0.0;
            }
        }

        /// <summary>True when the filters hold nothing (silence in gives exactly silence out).</summary>
        public bool AtRest
        {
            get
            {
                for (int c = 0; c < channels; c++)
                    if (s1x1[c] != 0 || s1x2[c] != 0 || s1y1[c] != 0 || s1y2[c] != 0 || s2x1[c] != 0 || s2x2[c] != 0 || s2y1[c] != 0 || s2y2[c] != 0)
                        return false;
                return true;
            }
        }

        /// <summary>A silent buffer: with the filters at rest only the frames are counted (no per-sample work).</summary>
        public void FeedSilence(int frames, float[] zeros, List<double> output)
        {
            if (!AtRest) { Feed(zeros, frames, output); return; }
            while (frames > 0)
            {
                int n = Math.Min(frames, block - filled);
                filled += n;
                frames -= n;
                if (filled >= block) EndBlock(output);
            }
        }

        public const double DeepFloorDb = -100.0;

        /// <summary>Unclamped versions (down to DeepFloorDb), for an app's own level after it has been turned down.</summary>
        public static double EnergyToLufsDeep(double energy)
        {
            return energy <= 0 ? DeepFloorDb : Math.Max(DeepFloorDb, -0.691 + 10.0 * Math.Log10(energy));
        }

        public static double EnergyToRmsDbDeep(double energy, int channels)
        {
            return energy <= 0 ? DeepFloorDb : Math.Max(DeepFloorDb, 10.0 * Math.Log10(energy / channels));
        }

        public static double EnergyToLufs(double energy)
        {
            return energy <= 0 ? AppInfo.MeterFloorDb : Math.Max(AppInfo.MeterFloorDb, -0.691 + 10.0 * Math.Log10(energy));
        }

        public static double EnergyToRmsDb(double energy, int channels)
        {
            return energy <= 0 ? AppInfo.MeterFloorDb : Math.Max(AppInfo.MeterFloorDb, 10.0 * Math.Log10(energy / channels));
        }
    }

    class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEvent Done = new ManualResetEvent(false);
        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation) { Done.Set(); }
    }

    /// <summary>Loudness of one process (and its children) through process loopback.</summary>
    class LoudnessCapture : ILevelSource, IDeepLevel
    {
        public const double MeterWindowS = KWeightedMeter.BlockFrames * 2.0 / KWeightedMeter.SampleRate;   // last 2 blocks
        const double StaleS = 0.25;
        const int Channels = 2;
        readonly int pid;
        readonly string mode;
        Thread thread;
        volatile bool stop;
        readonly ManualResetEvent ready = new ManualResetEvent(false);
        string error;
        readonly object gate = new object();
        readonly List<double> energies = new List<double>();
        double lastData = -1e9;

        public LoudnessCapture(int pid, string mode)
        {
            this.pid = pid;
            this.mode = mode;
        }

        public bool IsProcess { get { return true; } }

        volatile bool started;
        double beganAt;
        public bool Started { get { return started; } }
        public string Error { get { return error ?? "no answer from Windows"; } }

        /// <summary>Starts without waiting: Alive turns false when it did not work.</summary>
        public void Begin()
        {
            if (thread != null) throw new InvalidOperationException("already capturing");
            beganAt = Clock.Now;
            thread = new Thread(Run) { IsBackground = true, Name = "lufs-" + pid };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void WaitStarted(int timeoutMs = 3000)
        {
            if (!ready.WaitOne(timeoutMs))
            {
                stop = true;
                throw new Exception("process loopback activation timed out");
            }
            if (error != null)
            {
                throw new Exception(error);
            }
        }

        public void Stop()
        {
            // no Join: a silent app's thread takes up to 0.1 s to notice, and waiting for each in turn froze the window
            stop = true;
            thread = null;
        }

        public bool Alive { get { var t = thread; return t != null && t.IsAlive && (started || Clock.Now - beganAt < 5.0); } }

        double? Energy()
        {
            lock (gate)
            {
                if (energies.Count == 0 || Clock.Now - lastData > StaleS) return null;
                int n = Math.Min(2, energies.Count);
                double sum = 0;
                for (int i = energies.Count - n; i < energies.Count; i++) sum += energies[i];
                return sum / n;
            }
        }

        public double LevelDb
        {
            get
            {
                double? energy = Energy();
                if (!energy.HasValue) return AppInfo.MeterFloorDb;
                return mode == "rms" ? KWeightedMeter.EnergyToRmsDb(energy.Value, Channels) : KWeightedMeter.EnergyToLufs(energy.Value);
            }
        }

        /// <summary>Level without the −60 floor: an app turned well down can measure below −60 and still be playing.</summary>
        public double DeepLevelDb
        {
            get
            {
                double? energy = Energy();
                if (!energy.HasValue) return KWeightedMeter.DeepFloorDb;
                return mode == "rms" ? KWeightedMeter.EnergyToRmsDbDeep(energy.Value, Channels) : KWeightedMeter.EnergyToLufsDeep(energy.Value);
            }
        }

        IAudioClient Activate()
        {
            IntPtr parameters = Marshal.AllocHGlobal(12);
            IntPtr prop = Marshal.AllocHGlobal(24);
            IActivateAudioInterfaceAsyncOperation operation = null;
            try
            {
                Marshal.WriteInt32(parameters, 0, 1);       // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
                Marshal.WriteInt32(parameters, 4, pid);
                Marshal.WriteInt32(parameters, 8, 0);       // PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
                for (int i = 0; i < 24; i += 4) Marshal.WriteInt32(prop, i, 0);
                Marshal.WriteInt16(prop, 0, 65);            // VT_BLOB
                Marshal.WriteInt32(prop, 8, 12);            // cbSize
                Marshal.WriteIntPtr(prop, 16, parameters);  // pBlobData (x64 layout)
                var handler = new ActivationHandler();
                Native.ActivateAudioInterfaceAsync("VAD\\Process_Loopback", Native.IID_IAudioClient, prop, handler, out operation);
                if (!handler.Done.WaitOne(3000)) throw new Exception("activation did not complete");
                int hr;
                object unknown;
                operation.GetActivateResult(out hr, out unknown);
                if (hr < 0 || unknown == null) throw new Exception(string.Format("activation failed (0x{0:X8})", hr));
                return (IAudioClient)unknown;
            }
            finally
            {
                Native.Release(operation);    // one leaked per capture start otherwise
                Marshal.FreeHGlobal(prop);
                Marshal.FreeHGlobal(parameters);
            }
        }

        void Run()
        {
            IAudioClient client = null;
            IAudioCaptureClient capture = null;
            IntPtr evt = IntPtr.Zero;
            IntPtr format = IntPtr.Zero;
            try
            {
                try
                {
                    client = Activate();
                    format = Marshal.AllocHGlobal(18);
                    Marshal.WriteInt16(format, 0, 1);                                        // WAVE_FORMAT_PCM
                    Marshal.WriteInt16(format, 2, Channels);
                    Marshal.WriteInt32(format, 4, KWeightedMeter.SampleRate);
                    Marshal.WriteInt32(format, 8, KWeightedMeter.SampleRate * Channels * 2);
                    Marshal.WriteInt16(format, 12, Channels * 2);
                    Marshal.WriteInt16(format, 14, 16);
                    Marshal.WriteInt16(format, 16, 0);
                    // loopback | event callback | autoconvert PCM | default-quality resampling; shared, 200 ms buffer
                    int flags = 0x00020000 | 0x00040000 | unchecked((int)0x80000000) | 0x08000000;
                    client.Initialize(0, flags, 2000000, 0, format, IntPtr.Zero);
                    evt = Native.CreateEventW(IntPtr.Zero, false, false, IntPtr.Zero);
                    client.SetEventHandle(evt);
                    Guid iid = Native.IID_IAudioCaptureClient;
                    object service;
                    client.GetService(ref iid, out service);
                    capture = (IAudioCaptureClient)service;
                    client.Start();
                    started = true;
                }
                catch (Exception e)
                {
                    error = "pid=" + pid + " " + e.Message;
                    return;
                }
                finally { ready.Set(); }

                var meter = new KWeightedMeter(Channels, weighted: mode != "rms");
                var samples = new float[0];
                var raw = new short[0];
                var blocks = new List<double>();
                while (!stop)
                {
                    Native.WaitForSingleObject(evt, 100);
                    while (!stop)
                    {
                        int packet;
                        capture.GetNextPacketSize(out packet);
                        if (packet == 0) break;
                        IntPtr data;
                        int frames, bufferFlags;
                        long devicePosition, qpc;
                        int hr = capture.GetBuffer(out data, out frames, out bufferFlags, out devicePosition, out qpc);
                        if (hr < 0) throw new COMException("GetBuffer", hr);
                        bool silent = false;
                        if (frames > 0)
                        {
                            int count = frames * Channels;
                            if (samples.Length < count) { samples = new float[count]; raw = new short[count]; }
                            silent = (bufferFlags & 0x2) != 0 || data == IntPtr.Zero;           // AUDCLNT_BUFFERFLAGS_SILENT
                            if (silent)
                                Array.Clear(samples, 0, count);
                            else
                            {
                                Marshal.Copy(data, raw, 0, count);
                                for (int i = 0; i < count; i++) samples[i] = raw[i] / 32768f;
                            }
                        }
                        capture.ReleaseBuffer(frames);
                        if (frames > 0)
                        {
                            blocks.Clear();
                            if (silent) meter.FeedSilence(frames, samples, blocks);
                            else meter.Feed(samples, frames, blocks);
                            if (blocks.Count > 0)
                            {
                                lock (gate)
                                {
                                    energies.AddRange(blocks);
                                    if (energies.Count > 8) energies.RemoveRange(0, energies.Count - 8);
                                    lastData = Clock.Now;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                error = error ?? ("pid=" + pid + " " + e.Message);
            }
            finally
            {
                try { if (client != null) client.Stop(); } catch { }
                Native.Release(capture);
                Native.Release(client);
                if (evt != IntPtr.Zero) Native.CloseHandle(evt);
                if (format != IntPtr.Zero) Marshal.FreeHGlobal(format);
            }
        }
    }
}
