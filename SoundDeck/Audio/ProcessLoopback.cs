using System.Runtime.InteropServices;
using NAudio.Wave;

namespace SoundDeck.Audio;

/// <summary>
/// Captures what one process (and its children) plays, on whichever device it plays it.
/// Uses the Windows 10 2004+ process loopback API.
/// </summary>
public sealed class ProcessLoopback : IDisposable
{
    private readonly uint _pid;
    private readonly RingInput _ring = new();
    private readonly ManualResetEvent _stop = new(false);
    private readonly Thread _thread;

    public ISampleProvider Output => _ring;
    public string? Error { get; private set; }

    public ProcessLoopback(uint pid)
    {
        _pid = pid;
        _thread = new Thread(Run) { IsBackground = true, Name = $"Loopback {pid}", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Dispose()
    {
        _stop.Set();
        _thread.Join(2000);
    }

    private void Run()
    {
        IAudioClient? client = null;
        try
        {
            client = Activate(_pid);
            using var ready = new AutoResetEvent(false);
            const uint loopback = 0x00020000, eventCallback = 0x00040000;
            var fmt = Marshal.AllocHGlobal(Marshal.SizeOf(Fmt.Wave));
            try
            {
                Marshal.StructureToPtr(Fmt.Wave, fmt, false);
                Check(client.Initialize(0, loopback | eventCallback, 200000, 0, fmt, IntPtr.Zero));
            }
            finally { Marshal.FreeHGlobal(fmt); }
            Check(client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle()));
            var iid = typeof(IAudioCaptureClient).GUID;
            Check(client.GetService(ref iid, out var service));
            var capture = (IAudioCaptureClient)service;
            Check(client.Start());

            var silence = new float[Fmt.Ms(100)];
            WaitHandle[] waits = [_stop, ready];
            while (WaitHandle.WaitAny(waits, 200) != 0)
            {
                while (true)
                {
                    Check(capture.GetNextPacketSize(out uint next));
                    if (next == 0) break;
                    Check(capture.GetBuffer(out var data, out uint frames, out uint flags, out _, out _));
                    int samples = (int)frames * Fmt.Channels;
                    if ((flags & 2) != 0) // AUDCLNT_BUFFERFLAGS_SILENT
                        for (int left = samples; left > 0; left -= silence.Length)
                            _ring.Write(silence.AsSpan(0, Math.Min(left, silence.Length)));
                    else
                        unsafe { _ring.Write(new ReadOnlySpan<float>((void*)data, samples)); }
                    Check(capture.ReleaseBuffer(frames));
                }
            }
            client.Stop();
        }
        catch (Exception e) { Error = e.Message; }
        finally { if (client != null) Marshal.ReleaseComObject(client); }
    }

    private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);

    private static IAudioClient Activate(uint pid)
    {
        // AUDIOCLIENT_ACTIVATION_PARAMS { ProcessLoopback, pid, IncludeProcessTree }
        var blob = Marshal.AllocHGlobal(12);
        // PROPVARIANT { VT_BLOB, size, pointer }
        var prop = Marshal.AllocHGlobal(24);
        try
        {
            Marshal.WriteInt32(blob, 0, 1);
            Marshal.WriteInt32(blob, 4, unchecked((int)pid));
            Marshal.WriteInt32(blob, 8, 0);
            for (int i = 0; i < 24; i += 4) Marshal.WriteInt32(prop, i, 0);
            Marshal.WriteInt16(prop, 0, 65);
            Marshal.WriteInt32(prop, 8, 12);
            Marshal.WriteIntPtr(prop, 16, blob);

            var iid = typeof(IAudioClient).GUID;
            var handler = new Handler();
            Check(ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", ref iid, prop, handler, out var op));
            if (!handler.Done.Wait(5000)) throw new TimeoutException("Windows did not start capturing this app.");
            Check(op.GetActivateResult(out int hr, out var unk));
            Check(hr);
            return (IAudioClient)unk;
        }
        finally { Marshal.FreeHGlobal(prop); Marshal.FreeHGlobal(blob); }
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid iid,
        IntPtr activationParams, IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation op);

    [ComVisible(true)]
    private sealed class Handler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new();
        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op) { Done.Set(); return 0; }
    }
}

[ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAgileObject { }

[ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceCompletionHandler
{
    [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op);
}

[ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceAsyncOperation
{
    [PreserveSig] int GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object unk);
}

[ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    [PreserveSig] int Initialize(int shareMode, uint flags, long bufferDuration, long periodicity, IntPtr format, IntPtr session);
    [PreserveSig] int GetBufferSize(out uint frames);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out uint frames);
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
    [PreserveSig] int GetMixFormat(out IntPtr format);
    [PreserveSig] int GetDevicePeriod(out long normal, out long minimum);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr handle);
    [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
}

[ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
    [PreserveSig] int ReleaseBuffer(uint frames);
    [PreserveSig] int GetNextPacketSize(out uint frames);
}
