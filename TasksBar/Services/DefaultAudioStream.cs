using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.Wave;

namespace TasksBar.Services
{
    /// <summary>
    /// A shared-mode WASAPI stream on Windows' "default output" virtual device rather than on a specific
    /// device. Windows routes it like a media player's sound: it follows the app's own output choice
    /// (Windows' app volume settings, SteelSeries Sonar's Game/Chat/Media mixes and the like) and moves
    /// live when that changes or the default device switches. Windows converts the format for whatever
    /// device it ends up on, so the source can always be 48 kHz stereo float.
    /// </summary>
    internal sealed class DefaultAudioStream : IDisposable
    {
        public static readonly WaveFormat Format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

        private readonly IWaveProvider _source;
        private readonly Thread _thread;
        private volatile bool _stopping;

        /// <summary>False once the stream stopped by itself (no device, or it failed).</summary>
        public bool IsRunning => _thread.IsAlive && !_stopping;

        public DefaultAudioStream(IWaveProvider source)
        {
            _source = source;
            // A thread of its own (MTA), which is also where the audio interface gets activated
            _thread = new Thread(Run) { IsBackground = true, Name = "Typing sounds", Priority = ThreadPriority.AboveNormal };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        public void Dispose()
        {
            _stopping = true;
            if (Thread.CurrentThread != _thread) _thread.Join(500);
        }

        private void Run()
        {
            IAudioClient? client = null;
            IAudioRenderClient? render = null;
            IntPtr format = IntPtr.Zero;
            using var ready = new AutoResetEvent(false);
            try
            {
                client = Activate();
                if (client == null || _stopping) return;

                format = Marshal.AllocHGlobal(18);
                WriteFormat(format);
                const int AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
                const int AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
                const int AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = unchecked((int)0x80000000);
                client.Initialize(0, AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                                  300_000 /* 30 ms */, 0, format, IntPtr.Zero);
                client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());
                client.GetBufferSize(out uint bufferFrames);
                var iid = typeof(IAudioRenderClient).GUID;
                client.GetService(ref iid, out object service);
                render = (IAudioRenderClient)service;

                int blockAlign = Format.BlockAlign;
                var bytes = new byte[bufferFrames * blockAlign];
                Fill(render, bytes, bufferFrames, blockAlign);
                client.Start();

                while (!_stopping)
                {
                    ready.WaitOne(200);
                    if (_stopping) break;
                    client.GetCurrentPadding(out uint padding);
                    uint frames = bufferFrames - padding;
                    if (frames > 0) Fill(render, bytes, frames, blockAlign);
                }
                client.Stop();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Typing sounds can't play: {ex.Message}");
            }
            finally
            {
                _stopping = true;
                if (render != null) Marshal.ReleaseComObject(render);
                if (client != null) Marshal.ReleaseComObject(client);
                if (format != IntPtr.Zero) Marshal.FreeHGlobal(format);
            }
        }

        private void Fill(IAudioRenderClient render, byte[] bytes, uint frames, int blockAlign)
        {
            int count = (int)frames * blockAlign;
            _source.Read(bytes, 0, count);
            render.GetBuffer(frames, out IntPtr data);
            Marshal.Copy(bytes, 0, data, count);
            render.ReleaseBuffer(frames, 0);
        }

        private static void WriteFormat(IntPtr p)
        {
            // WAVEFORMATEX, IEEE float
            Marshal.WriteInt16(p, 0, 3);                              // wFormatTag
            Marshal.WriteInt16(p, 2, (short)Format.Channels);         // nChannels
            Marshal.WriteInt32(p, 4, Format.SampleRate);              // nSamplesPerSec
            Marshal.WriteInt32(p, 8, Format.AverageBytesPerSecond);   // nAvgBytesPerSec
            Marshal.WriteInt16(p, 12, (short)Format.BlockAlign);      // nBlockAlign
            Marshal.WriteInt16(p, 14, 32);                            // wBitsPerSample
            Marshal.WriteInt16(p, 16, 0);                             // cbSize
        }

        // --- activation of the default render device interface ---

        private const string DEVINTERFACE_AUDIO_RENDER = "{E6327CAD-DCEC-4949-AE8A-991E976A79D2}";

        private IAudioClient? Activate()
        {
            var handler = new CompletionHandler();
            ActivateAudioInterfaceAsync(DEVINTERFACE_AUDIO_RENDER, typeof(IAudioClient).GUID, IntPtr.Zero, handler, out var operation);
            try
            {
                if (!handler.Done.WaitOne(5000)) return null;
                operation.GetActivateResult(out int hr, out object? iface);
                Marshal.ThrowExceptionForHR(hr);
                return iface as IAudioClient;
            }
            finally
            {
                Marshal.ReleaseComObject(operation);
                handler.Done.Dispose();
            }
        }

        [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
        private static extern void ActivateAudioInterfaceAsync(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            IntPtr activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler,
            out IActivateAudioInterfaceAsyncOperation activationOperation);

        [ComVisible(true)]
        [ClassInterface(ClassInterfaceType.None)]
        private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
        {
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
            public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
            {
                try { Done.Set(); } catch (ObjectDisposedException) { }
            }
        }

        [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IActivateAudioInterfaceCompletionHandler
        {
            void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
        }

        [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IActivateAudioInterfaceAsyncOperation
        {
            void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
        }

        [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAgileObject { }

        [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            void Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);
            void GetBufferSize(out uint bufferFrames);
            void GetStreamLatency(out long latency);
            void GetCurrentPadding(out uint paddingFrames);
            void IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
            void GetMixFormat(out IntPtr format);
            void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
            void Start();
            void Stop();
            void Reset();
            void SetEventHandle(IntPtr eventHandle);
            void GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }

        [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioRenderClient
        {
            void GetBuffer(uint framesRequested, out IntPtr data);
            void ReleaseBuffer(uint framesWritten, int flags);
        }
    }
}
