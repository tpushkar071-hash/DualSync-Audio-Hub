using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DualSync.Audio
{
    /// <summary>
    /// Captures system playback audio using Windows Process Loopback (excluding this process)
    /// so audio continues flowing even when the host speaker endpoint is muted, with fallback
    /// to standard WASAPI loopback on older Windows builds.
    /// </summary>
    public class AudioCapture : IDisposable
    {
        private const string VirtualAudioDeviceProcessLoopback = "VAD\\Process_Loopback";
        private const int AudclntSharmodeShared = 0;
        private const int AudclntStreamflagsLoopback = 0x00020000;
        private const int AudclntStreamflagsEventCallback = 0x00040000;
        private const int AudclntBufferflagsSilent = 0x2;
        private const ushort VtBlob = 65;

        private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        private static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

        private WasapiLoopbackCapture? fallbackCapture;
        private WaveFormat? captureFormat;

        private IAudioClient? processAudioClient;
        private IAudioCaptureClient? processCaptureClient;
        private AutoResetEvent? sampleReadyEvent;
        private CancellationTokenSource? captureCts;
        private Thread? captureThread;
        private volatile bool isRunning;

        public bool IsProcessLoopback { get; private set; }

        public WaveFormat Format =>
            captureFormat
            ?? fallbackCapture?.WaveFormat
            ?? throw new InvalidOperationException("Audio capture has not started.");

        public event EventHandler<WaveInEventArgs>? DataAvailable;

        public void Start()
        {
            if (isRunning)
                return;

            if (TryStartProcessLoopback())
            {
                IsProcessLoopback = true;
                isRunning = true;
                return;
            }

            IsProcessLoopback = false;
            fallbackCapture = new WasapiLoopbackCapture();
            captureFormat = fallbackCapture.WaveFormat;
            fallbackCapture.DataAvailable += OnFallbackDataAvailable;
            fallbackCapture.StartRecording();
            isRunning = true;
        }

        private void OnFallbackDataAvailable(object? sender, WaveInEventArgs e)
        {
            DataAvailable?.Invoke(this, e);
        }

        private bool TryStartProcessLoopback()
        {
            IAudioClient? client = null;
            IAudioCaptureClient? capClient = null;
            AutoResetEvent? evt = null;

            try
            {
                int sampleRate = GetPreferredSampleRate();
                var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);

                // Activate on a thread-pool MTA thread to avoid any UI STA SynchronizationContext deadlock.
                client = Task.Run(ActivateProcessLoopbackClientAsync).GetAwaiter().GetResult();
                if (client == null)
                    return false;

                bool useEventCallback = true;
                int hr = InitializeClient(client, format, AudclntStreamflagsLoopback | AudclntStreamflagsEventCallback);
                if (hr < 0)
                {
                    useEventCallback = false;
                    hr = InitializeClient(client, format, AudclntStreamflagsLoopback);
                }

                if (hr < 0)
                {
                    ReleaseCom(client);
                    return false;
                }

                if (useEventCallback)
                {
                    evt = new AutoResetEvent(false);
                    hr = client.SetEventHandle(evt.SafeWaitHandle.DangerousGetHandle());
                    if (hr < 0)
                    {
                        evt.Dispose();
                        evt = null;
                        useEventCallback = false;
                    }
                }

                client.GetService(IidIAudioCaptureClient, out object capObj);
                capClient = (IAudioCaptureClient)capObj;

                hr = client.Start();
                if (hr < 0)
                {
                    evt?.Dispose();
                    ReleaseCom(capClient);
                    ReleaseCom(client);
                    return false;
                }

                processAudioClient = client;
                processCaptureClient = capClient;
                sampleReadyEvent = evt;
                captureFormat = format;
                captureCts = new CancellationTokenSource();

                var token = captureCts.Token;
                captureThread = new Thread(() => ProcessCaptureLoop(capClient, evt, format.BlockAlign, useEventCallback, token))
                {
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal,
                    Name = "DualSync.ProcessLoopback"
                };
                captureThread.Start();
                return true;
            }
            catch
            {
                evt?.Dispose();
                ReleaseCom(capClient);
                ReleaseCom(client);
                return false;
            }
        }

        private static int GetPreferredSampleRate()
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                int sr = def.AudioClient.MixFormat.SampleRate;
                if (sr >= 8000 && sr <= 192000)
                    return sr;
            }
            catch
            {
            }
            return 48000;
        }

        private static Task<IAudioClient?> ActivateProcessLoopbackClientAsync()
        {
            var actParams = new AUDIOCLIENT_ACTIVATION_PARAMS
            {
                ActivationType = AUDIOCLIENT_ACTIVATION_TYPE.ProcessLoopback,
                ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
                {
                    TargetProcessId = (uint)Environment.ProcessId,
                    ProcessLoopbackMode = PROCESS_LOOPBACK_MODE.ExcludeTargetProcessTree
                }
            };

            int paramsSize = Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>();
            IntPtr paramsPtr = Marshal.AllocHGlobal(paramsSize);
            IntPtr propPtr = IntPtr.Zero;

            try
            {
                Marshal.StructureToPtr(actParams, paramsPtr, false);

                var prop = new PROPVARIANT
                {
                    vt = VtBlob,
                    cbSize = (uint)paramsSize,
                    pBlobData = paramsPtr
                };

                propPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PROPVARIANT>());
                Marshal.StructureToPtr(prop, propPtr, false);

                var handler = new CompletionHandler();
                ActivateAudioInterfaceAsync(
                    VirtualAudioDeviceProcessLoopback,
                    IidIAudioClient,
                    propPtr,
                    handler,
                    out _);

                return WaitWithTimeoutAsync(handler.Task, TimeSpan.FromSeconds(3));
            }
            finally
            {
                if (propPtr != IntPtr.Zero) Marshal.FreeHGlobal(propPtr);
                Marshal.FreeHGlobal(paramsPtr);
            }
        }

        private static async Task<IAudioClient?> WaitWithTimeoutAsync(Task<IAudioClient> task, TimeSpan timeout)
        {
            var completed = await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false);
            if (completed != task)
                return null;
            return await task.ConfigureAwait(false);
        }

        private static int InitializeClient(IAudioClient client, WaveFormat format, int streamFlags)
        {
            var wfx = new WAVEFORMATEX
            {
                wFormatTag = (ushort)format.Encoding,
                nChannels = (ushort)format.Channels,
                nSamplesPerSec = (uint)format.SampleRate,
                nAvgBytesPerSec = (uint)format.AverageBytesPerSecond,
                nBlockAlign = (ushort)format.BlockAlign,
                wBitsPerSample = (ushort)format.BitsPerSample,
                cbSize = 0
            };

            IntPtr wfPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEX>());
            try
            {
                Marshal.StructureToPtr(wfx, wfPtr, false);
                return client.Initialize(AudclntSharmodeShared, streamFlags, 200000, 0, wfPtr, IntPtr.Zero);
            }
            finally
            {
                Marshal.FreeHGlobal(wfPtr);
            }
        }

        private void ProcessCaptureLoop(
            IAudioCaptureClient capClient,
            AutoResetEvent? evt,
            int bytesPerFrame,
            bool useEventCallback,
            CancellationToken token)
        {
            byte[] buffer = new byte[Math.Max(4096, bytesPerFrame * 2048)];

            while (!token.IsCancellationRequested)
            {
                if (useEventCallback && evt != null)
                {
                    evt.WaitOne(20);
                }
                else
                {
                    Thread.Sleep(10);
                }

                if (token.IsCancellationRequested)
                    break;

                try
                {
                    while (!token.IsCancellationRequested &&
                           capClient.GetNextPacketSize(out uint packetFrames) == 0 &&
                           packetFrames > 0)
                    {
                        int hr = capClient.GetBuffer(out IntPtr dataPtr, out uint numFrames, out int flags, out _, out _);
                        if (hr < 0)
                            break;

                        try
                        {
                            int byteCount = (int)numFrames * bytesPerFrame;
                            if (byteCount > 0)
                            {
                                if (buffer.Length < byteCount)
                                    buffer = new byte[byteCount];

                                if ((flags & AudclntBufferflagsSilent) != 0 || dataPtr == IntPtr.Zero)
                                {
                                    Array.Clear(buffer, 0, byteCount);
                                }
                                else
                                {
                                    Marshal.Copy(dataPtr, buffer, 0, byteCount);
                                }

                                DataAvailable?.Invoke(this, new WaveInEventArgs(buffer, byteCount));
                            }
                        }
                        finally
                        {
                            capClient.ReleaseBuffer(numFrames);
                        }
                    }
                }
                catch
                {
                    if (token.IsCancellationRequested)
                        break;
                }
            }
        }

        public void Stop()
        {
            isRunning = false;

            if (captureCts != null)
            {
                try { captureCts.Cancel(); } catch { }
            }

            try { sampleReadyEvent?.Set(); } catch { }

            if (captureThread != null && captureThread.IsAlive)
            {
                captureThread.Join(1000);
            }
            captureThread = null;

            if (processAudioClient != null)
            {
                try { processAudioClient.Stop(); } catch { }
            }

            ReleaseCom(processCaptureClient);
            processCaptureClient = null;

            ReleaseCom(processAudioClient);
            processAudioClient = null;

            sampleReadyEvent?.Dispose();
            sampleReadyEvent = null;

            captureCts?.Dispose();
            captureCts = null;

            if (fallbackCapture != null)
            {
                try { fallbackCapture.DataAvailable -= OnFallbackDataAvailable; } catch { }
                try { fallbackCapture.StopRecording(); } catch { }
                try { fallbackCapture.Dispose(); } catch { }
                fallbackCapture = null;
            }

            captureFormat = null;
            IsProcessLoopback = false;
        }

        public void Dispose()
        {
            Stop();
        }

        private static void ReleaseCom(object? obj)
        {
            if (obj != null && Marshal.IsComObject(obj))
            {
                try { Marshal.FinalReleaseComObject(obj); } catch { }
            }
        }

        private enum AUDIOCLIENT_ACTIVATION_TYPE
        {
            Default = 0,
            ProcessLoopback = 1
        }

        private enum PROCESS_LOOPBACK_MODE
        {
            IncludeTargetProcessTree = 0,
            ExcludeTargetProcessTree = 1
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
        {
            public uint TargetProcessId;
            public PROCESS_LOOPBACK_MODE ProcessLoopbackMode;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AUDIOCLIENT_ACTIVATION_PARAMS
        {
            public AUDIOCLIENT_ACTIVATION_TYPE ActivationType;
            public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPVARIANT
        {
            public ushort vt;
            public ushort wReserved1;
            public ushort wReserved2;
            public ushort wReserved3;
            public uint cbSize;
            public IntPtr pBlobData;
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
        private interface IActivateAudioInterfaceAsyncOperation
        {
            void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
        private interface IActivateAudioInterfaceCompletionHandler
        {
            void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90")]
        private interface IAgileObject
        {
        }

        [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
        private static extern void ActivateAudioInterfaceAsync(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            IntPtr activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler,
            out IActivateAudioInterfaceAsyncOperation activationOperation);

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
        private interface IAudioClient
        {
            [PreserveSig] int Initialize(int shareMode, int streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
            [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
            [PreserveSig] int GetStreamLatency(out long phnsLatency);
            [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
            [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
            [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
            [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr eventHandle);
            [PreserveSig] int GetService([MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
        private interface IAudioCaptureClient
        {
            [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out int pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
            [PreserveSig] int ReleaseBuffer(uint numFramesRead);
            [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
        }

        private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
        {
            private readonly TaskCompletionSource<IAudioClient> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task<IAudioClient> Task => tcs.Task;

            public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
            {
                try
                {
                    activateOperation.GetActivateResult(out int hr, out object activatedInterface);
                    if (hr < 0)
                    {
                        tcs.TrySetException(Marshal.GetExceptionForHR(hr)!);
                        return;
                    }

                    tcs.TrySetResult((IAudioClient)activatedInterface);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }
        }
    }
}