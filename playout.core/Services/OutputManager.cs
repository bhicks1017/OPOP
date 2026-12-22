using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using OPOP.Core.Interfaces;

namespace OPOP.Core.Services
{
    /// <summary>
    /// Manages one or more IOutput destinations and background sender threads.
    /// Uses bounded queues to keep latency low and avoid A/V drift under load.
    /// </summary>
    public class OutputManager : IDisposable
    {
        private readonly List<IOutput> _outputs = new List<IOutput>();
        private readonly BlockingCollection<VideoFrameItem> _videoQueue = new BlockingCollection<VideoFrameItem>(new ConcurrentQueue<VideoFrameItem>(), 3);
        private readonly BlockingCollection<AudioFrameItem> _audioQueue = new BlockingCollection<AudioFrameItem>(new ConcurrentQueue<AudioFrameItem>(), 64);
        private readonly Thread _videoWorker;
        private readonly Thread _audioWorker;
        private long _queuedAudioFrames = 0;
        private const int LiveAudioQueueTargetLatencyMs = 80;
        private int _startedWidth = 0;
        private int _startedHeight = 0;
        private int _startedFps = 0;
        private bool _hasStarted = false;

        /// <summary>
        /// Raised whenever an audio frame is enqueued (from either clip playback or a
        /// live source - both paths funnel through EnqueueAudioFrame), carrying the
        /// peak level (0.0-1.0 linear) for the left and right channels of that block.
        /// Mono sources report the same level on both channels.
        /// </summary>
        public event Action<float, float>? AudioLevelChanged;

        public OutputManager()
        {
            _videoWorker = new Thread(VideoWorkerLoop) { IsBackground = true, Name = "OutputManager.VideoSender" };
            _audioWorker = new Thread(AudioWorkerLoop) { IsBackground = true, Name = "OutputManager.AudioSender" };
            _videoWorker.Start();
            _audioWorker.Start();
        }

        public void AddOutput(IOutput output)
        {
            lock (_outputs)
            {
                _outputs.Add(output);
                // If outputs have already been started, start this new output immediately
                if (_hasStarted && _startedWidth > 0 && _startedHeight > 0)
                {
                    try { output.Start(_startedWidth, _startedHeight, _startedFps); } catch { }
                }
            }
        }

        public void RemoveOutput(IOutput output)
        {
            lock (_outputs)
            {
                _outputs.Remove(output);
            }
        }

        public void EnqueueFrame(ReadOnlyMemory<byte> rgbaFrame, int width, int height)
        {
            var copy = new byte[width * height * 4];
            rgbaFrame.Span.CopyTo(copy);
            var item = new VideoFrameItem(copy, width, height);

            // Keep most-recent video frames: drop oldest if queue is full.
            if (!_videoQueue.TryAdd(item))
            {
                try { _videoQueue.TryTake(out _); } catch { }
                try { _videoQueue.TryAdd(item); } catch { }
            }
        }

        public bool EnqueueAudioFrame(ReadOnlyMemory<float> samples, int channels, int sampleRate)
        {
            if (channels <= 0 || sampleRate <= 0 || samples.IsEmpty)
                return false;

            var copy = new float[samples.Length];
            samples.Span.CopyTo(copy);
            var item = new AudioFrameItem(copy, channels, sampleRate);

            try { RaiseAudioLevel(copy, channels); } catch { }

            // Audio must not be silently dropped - a dropped chunk here causes
            // real audible drift/pops later when a resync/restart is triggered
            // to compensate. Give it a short grace period to drain rather than
            // discarding immediately if a transient stall (e.g. video decode
            // hiccup) briefly backs up the queue.
            if (_audioQueue.TryAdd(item, 250))
            {
                Interlocked.Add(ref _queuedAudioFrames, copy.Length / channels);
                return true;
            }

            return false;
        }

        public bool EnqueueLiveAudioFrame(ReadOnlyMemory<float> samples, int channels, int sampleRate)
        {
            if (channels <= 0 || sampleRate <= 0 || samples.IsEmpty)
                return false;

            var copy = new float[samples.Length];
            samples.Span.CopyTo(copy);
            var item = new AudioFrameItem(copy, channels, sampleRate);

            try { RaiseAudioLevel(copy, channels); } catch { }

            // Keep live audio near real-time: if queue depth grows too large (for example
            // during brief UI/GC spikes while editing playlists), trim oldest buffered audio
            // before enqueue so live A/V does not stay 250-500ms behind.
            var maxQueuedFrames = Math.Max(1, (sampleRate * LiveAudioQueueTargetLatencyMs) / 1000);
            while (GetQueuedAudioFrames() > maxQueuedFrames)
            {
                if (!TryDropOldestAudioChunk())
                    break;
            }

            // Give the sender thread a brief chance to drain naturally before dropping.
            if (_audioQueue.TryAdd(item, 20))
            {
                Interlocked.Add(ref _queuedAudioFrames, copy.Length / channels);
                return true;
            }

            if (TryDropOldestAudioChunk() && _audioQueue.TryAdd(item, 20))
            {
                Interlocked.Add(ref _queuedAudioFrames, copy.Length / channels);
                return true;
            }

            return false;
        }

        private bool TryDropOldestAudioChunk()
        {
            if (!_audioQueue.TryTake(out var dropped))
                return false;

            var droppedFrames = dropped.Channels > 0 ? dropped.Samples.Length / dropped.Channels : 0;
            if (droppedFrames > 0)
            {
                Interlocked.Add(ref _queuedAudioFrames, -droppedFrames);
            }

            return true;
        }

        private void RaiseAudioLevel(float[] samples, int channels)
        {
            var handler = AudioLevelChanged;
            if (handler == null)
                return;

            float peakLeft = 0f;
            float peakRight = 0f;

            if (channels <= 1)
            {
                for (int i = 0; i < samples.Length; i++)
                {
                    var abs = Math.Abs(samples[i]);
                    if (abs > peakLeft) peakLeft = abs;
                }
                peakRight = peakLeft;
            }
            else
            {
                for (int i = 0; i + 1 < samples.Length; i += channels)
                {
                    var l = Math.Abs(samples[i]);
                    var r = Math.Abs(samples[i + 1]);
                    if (l > peakLeft) peakLeft = l;
                    if (r > peakRight) peakRight = r;
                }
            }

            handler(Math.Clamp(peakLeft, 0f, 1f), Math.Clamp(peakRight, 0f, 1f));
        }

        private void VideoWorkerLoop()
        {
            foreach (var video in _videoQueue.GetConsumingEnumerable())
            {
                try
                {
                    IOutput[] outputsSnapshot;
                    lock (_outputs) { outputsSnapshot = _outputs.ToArray(); }

                    foreach (var output in outputsSnapshot)
                    {
                        try
                        {
                            if (output.IsRunning)
                            {
                                output.SendFrame(video.Buffer, video.Width, video.Height);
                            }
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }
            }
        }

        private void AudioWorkerLoop()
        {
            foreach (var audio in _audioQueue.GetConsumingEnumerable())
            {
                try
                {
                    var dequeuedFrames = audio.Channels > 0 ? audio.Samples.Length / audio.Channels : 0;
                    if (dequeuedFrames > 0)
                    {
                        Interlocked.Add(ref _queuedAudioFrames, -dequeuedFrames);
                    }

                    IOutput[] outputsSnapshot;
                    lock (_outputs) { outputsSnapshot = _outputs.ToArray(); }

                    foreach (var output in outputsSnapshot)
                    {
                        try
                        {
                            if (!output.IsRunning)
                                continue;

                            if (output is IOutputAudio audioOutput)
                            {
                                audioOutput.SendAudioFrame(audio.Samples, audio.Channels, audio.SampleRate);
                            }
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }
            }
        }

        public void FlushAudioQueue()
        {
            while (_audioQueue.TryTake(out var audio))
            {
                var frames = audio.Channels > 0 ? audio.Samples.Length / audio.Channels : 0;
                if (frames > 0)
                {
                    Interlocked.Add(ref _queuedAudioFrames, -frames);
                }
            }

            if (Interlocked.Read(ref _queuedAudioFrames) < 0)
            {
                Interlocked.Exchange(ref _queuedAudioFrames, 0);
            }
        }

        public long GetQueuedAudioFrames()
        {
            var queued = Interlocked.Read(ref _queuedAudioFrames);
            return queued < 0 ? 0 : queued;
        }

        public void StartAll(int width, int height, int fps)
        {
            lock (_outputs)
            {
                _startedWidth = width;
                _startedHeight = height;
                _startedFps = fps;
                _hasStarted = true;
                foreach (var o in _outputs)
                {
                    try { o.Start(width, height, fps); } catch { }
                }
            }
        }

        public void StopAll()
        {
            lock (_outputs)
            {
                foreach (var o in _outputs)
                {
                    try { o.Stop(); } catch { }
                }
            }
        }

        public void Dispose()
        {
            _videoQueue.CompleteAdding();
            _audioQueue.CompleteAdding();
            try { _videoWorker.Join(500); } catch { }
            try { _audioWorker.Join(500); } catch { }
            lock (_outputs)
            {
                foreach (var o in _outputs) { try { o.Dispose(); } catch { } }
                _outputs.Clear();
            }
        }

        private record VideoFrameItem(byte[] Buffer, int Width, int Height);
        private record AudioFrameItem(float[] Samples, int Channels, int SampleRate);
    }
}
