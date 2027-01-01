using System;
using System.Threading;
using NAudio.Wave;

namespace Pynelith.Island.Services.Media
{
    /// <summary>
    /// 系统输出电平监听：用 WASAPI 回环采集"正在播放的声音"，经 1024 点 FFT 拆成 4 段频带，
    /// 供展开面板的律动条按音乐节奏跳动。
    ///
    /// 只采系统输出、不采麦克风，也不写入任何文件；由宿主在播放开始时启动、暂停或退出时释放，
    /// 因此空闲状态下不占用采集设备与 CPU。采集失败（无声卡、独占设备等）只会静默失效，
    /// 律动条退回原来的静态样子，不影响播放面板本身。
    /// </summary>
    public sealed class AudioLevelMonitor : IDisposable
    {
        /// <summary>频带数量，与律动条的竖条数一致。</summary>
        public const int BandCount = 4;

        private const int FftSize = 1024;

        // 四段频带的边界（Hz）：低频 / 中低频 / 中高频 / 高频。
        // 用对数分布而不是均分，鼓点与贝斯落在前两段，镲片与人声落在后两段。
        private static readonly double[] BandEdgesHz = { 40, 200, 800, 3200, 12000 };

        // 高频在音乐里的能量天然更低，按段补一点增益，四条竖条的幅度才接近。
        private static readonly float[] BandGain = { 1.0f, 1.0f, 1.15f, 1.35f };

        private readonly float[] _ring = new float[FftSize];
        private readonly double[] _re = new double[FftSize];
        private readonly double[] _im = new double[FftSize];
        private readonly float[] _hann = new float[FftSize];

        private WasapiLoopbackCapture? _capture;
        private int _ringPos;
        private int _ringFill;
        private int _sinceFft;

        // 最新一帧频带能量（0..1），整体替换而不是原地改写，UI 线程读到的永远是完整的一帧。
        private float[] _levels = new float[BandCount];
        private bool _disposed;

        public AudioLevelMonitor()
        {
            for (int i = 0; i < FftSize; i++)
            {
                _hann[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (FftSize - 1))));
            }
        }

        /// <summary>最新一帧四段频带能量（0..1，已做快攻慢放平滑）。</summary>
        public float[] Levels => Volatile.Read(ref _levels);

        /// <summary>开始监听系统输出。没有可用播放设备时抛出，由宿主静默忽略。</summary>
        public void Start()
        {
            if (_disposed || _capture != null)
            {
                return;
            }

            var capture = new WasapiLoopbackCapture();
            capture.DataAvailable += OnDataAvailable;
            capture.RecordingStopped += OnRecordingStopped;
            _capture = capture;

            try
            {
                capture.StartRecording();
            }
            catch
            {
                _capture = null;
                capture.DataAvailable -= OnDataAvailable;
                capture.RecordingStopped -= OnRecordingStopped;
                capture.Dispose();
                throw;
            }
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs e)
        {
            var capture = _capture;
            if (capture == null || e.BytesRecorded <= 0)
            {
                return;
            }

            WaveFormat format = capture.WaveFormat;
            int bytesPerSample = format.BitsPerSample / 8;
            int channels = format.Channels;
            if (bytesPerSample <= 0 || channels <= 0)
            {
                return;
            }

            int frameBytes = bytesPerSample * channels;
            int frames = e.BytesRecorded / frameBytes;

            for (int i = 0; i < frames; i++)
            {
                int offset = i * frameBytes;
                float sample = 0;
                for (int c = 0; c < channels; c++)
                {
                    sample += ReadSample(e.Buffer, offset + c * bytesPerSample, format);
                }

                sample /= channels;

                _ring[_ringPos] = sample;
                _ringPos = (_ringPos + 1) % FftSize;
                if (_ringFill < FftSize)
                {
                    _ringFill++;
                }
            }

            // 攒够 1/4 窗口的新样点才做一次 FFT：48kHz 下约 90 次/秒，
            // 比每个 10ms 缓冲都算一次省下四分之三的运算，视觉上完全看不出差别。
            if (_ringFill < FftSize)
            {
                return;
            }

            _sinceFft += frames;
            if (_sinceFft < FftSize / 4)
            {
                return;
            }

            _sinceFft = 0;
            Compute(capture.WaveFormat.SampleRate);
        }

        private void Compute(int sampleRate)
        {
            // 把环形缓冲按时间顺序摆进 FFT 输入，并加汉宁窗抑制频谱泄漏
            for (int i = 0; i < FftSize; i++)
            {
                _re[i] = _ring[(_ringPos + i) % FftSize] * _hann[i];
                _im[i] = 0;
            }

            Fft(_re, _im);

            double binHz = sampleRate / (double)FftSize;
            float[] previous = _levels;
            var next = new float[BandCount];

            for (int band = 0; band < BandCount; band++)
            {
                int lo = Math.Max(1, (int)(BandEdgesHz[band] / binHz));
                int hi = Math.Min(FftSize / 2 - 1, (int)(BandEdgesHz[band + 1] / binHz));

                double energy = 0;
                int count = 0;
                for (int i = lo; i <= hi; i++)
                {
                    double magnitude = Math.Sqrt(_re[i] * _re[i] + _im[i] * _im[i]) * 2.0 / FftSize;
                    energy += magnitude * magnitude;
                    count++;
                }

                double rms = count > 0 ? Math.Sqrt(energy / count) : 0;
                double db = 20.0 * Math.Log10(rms + 1e-9);

                // 把 -56dB（近乎静音）到 -10dB（响）映射到 0..1。
                // 区间收窄 + 用 0.8 的幂做扩张，让中等音量也能撑起大半根竖条，律动更明显。
                double value = Math.Clamp((db + 56.0) / 46.0, 0.0, 1.0);
                value = Math.Pow(value, 0.8);
                value = Math.Min(1.0, value * BandGain[band]);

                // 快攻慢放：鼓点立刻弹起，余音缓慢回落，避免整排竖条同时抽搐
                float target = (float)value;
                float prev = previous[band];
                float k = target > prev ? 0.8f : 0.16f;
                next[band] = prev + (target - prev) * k;
            }

            Volatile.Write(ref _levels, next);
        }

        private static float ReadSample(byte[] buffer, int offset, WaveFormat format)
        {
            if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
            {
                return BitConverter.ToSingle(buffer, offset);
            }

            if (format.BitsPerSample == 16)
            {
                return BitConverter.ToInt16(buffer, offset) / 32768f;
            }

            if (format.BitsPerSample == 32)
            {
                return (float)(BitConverter.ToInt32(buffer, offset) / 2147483648.0);
            }

            return 0f;
        }

        /// <summary>原地迭代基 2 FFT（Cooley-Tukey）。长度为 2 的幂。</summary>
        private static void Fft(double[] re, double[] im)
        {
            int n = re.Length;

            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1)
                {
                    j ^= bit;
                }

                j ^= bit;

                if (i < j)
                {
                    (re[i], re[j]) = (re[j], re[i]);
                    (im[i], im[j]) = (im[j], im[i]);
                }
            }

            for (int len = 2; len <= n; len <<= 1)
            {
                double angle = -2.0 * Math.PI / len;
                double wRe = Math.Cos(angle);
                double wIm = Math.Sin(angle);
                int half = len >> 1;

                for (int i = 0; i < n; i += len)
                {
                    double curRe = 1.0;
                    double curIm = 0.0;

                    for (int k = 0; k < half; k++)
                    {
                        int a = i + k;
                        int b = a + half;

                        double tRe = re[b] * curRe - im[b] * curIm;
                        double tIm = re[b] * curIm + im[b] * curRe;

                        re[b] = re[a] - tRe;
                        im[b] = im[a] - tIm;
                        re[a] += tRe;
                        im[a] += tIm;

                        double nextRe = curRe * wRe - curIm * wIm;
                        curIm = curRe * wIm + curIm * wRe;
                        curRe = nextRe;
                    }
                }
            }
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs e)
        {
            // 设备被拔掉 / 独占占用时采集会自行结束：把能量清零，让律动条平滑收回静态高度，
            // 不在后台线程抛异常，也不影响正在播放的媒体面板。
            Volatile.Write(ref _levels, new float[BandCount]);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            var capture = _capture;
            _capture = null;
            if (capture == null)
            {
                return;
            }

            capture.DataAvailable -= OnDataAvailable;
            capture.RecordingStopped -= OnRecordingStopped;

            try
            {
                capture.StopRecording();
            }
            catch
            {
                // 设备已失效时停止会抛，忽略即可，后面照常释放。
            }

            try
            {
                capture.Dispose();
            }
            catch
            {
                // 同上：释放失败不应影响窗口退出流程。
            }
        }
    }
}
