using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Vox.Audio;

/// <summary>
/// Microphone capture with acoustic echo cancellation and noise suppression, using the
/// Windows Voice Capture DSP (CLSID_CWMAudioAEC) in source mode. The DSP opens the microphone
/// itself and uses the render device's output as echo reference, so Vox can be used on
/// speakers without hearing (and interrupting) itself. Output: 16 kHz mono 16-bit PCM.
/// </summary>
public sealed class AecMicCapture : IMicCapture
{
    private readonly MMDevice _captureDevice;
    private readonly MMDevice _renderDevice;
    private Thread? _thread;
    private volatile bool _running;
    private readonly ManualResetEventSlim _started = new();
    private Exception? _startError;
    private readonly FrameChunker _chunker = new(AudioFormats.FrameBytes);

    public event Action<ReadOnlyMemory<byte>>? FrameAvailable;
    public event Action<Exception>? Failed;
    public bool IsEchoCancelling => true;
    public bool IsRunning => _running;
    public string DeviceName => _captureDevice.FriendlyName;

    /// <summary>Diagnostics: ProcessOutput calls, calls that returned data, last HRESULT and status.</summary>
    public (long Calls, long DataCalls, int LastHr, uint LastStatus) Stats => (_calls, _dataCalls, _lastHr, _lastStatus);
    private long _calls, _dataCalls;
    private int _lastHr;
    private uint _lastStatus;

    public AecMicCapture(MMDevice? captureDevice = null, MMDevice? renderDevice = null)
    {
        _captureDevice = captureDevice ?? AudioDevices.DefaultCapture();
        _renderDevice = renderDevice ?? AudioDevices.DefaultRender();
    }

    /// <summary>Starts capture; throws if the DSP cannot be initialised (caller should fall back).</summary>
    public void Start()
    {
        if (_running) return;
        _startError = null;
        _started.Reset();
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "Vox AEC capture", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        _started.Wait(TimeSpan.FromSeconds(5));
        if (_startError is not null)
        {
            _running = false;
            throw new InvalidOperationException("Echo-onderdrukking (Voice Capture DSP) kon niet starten: " + _startError.Message, _startError);
        }
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        _thread?.Join(TimeSpan.FromSeconds(2));
        _thread = null;
    }

    public void Dispose() => Stop();

    private void Run()
    {
        object? dmo = null;
        IntPtr pbFormat = IntPtr.Zero;
        NativeMediaBuffer? buffer = null;
        bool timerSet = false;
        try
        {
            var type = Type.GetTypeFromCLSID(Guids.CLSID_CWMAudioAEC, throwOnError: true)!;
            dmo = Activator.CreateInstance(type)!;
            var props = (IPropertyStore)dmo;
            var media = (IMediaObject)dmo;

            SetInt(props, Pid.SystemMode, 0 /* SINGLE_CHANNEL_AEC */);
            int captureIndex = AudioDevices.IndexOf(DataFlow.Capture, _captureDevice);
            int renderIndex = AudioDevices.IndexOf(DataFlow.Render, _renderDevice);
            if (captureIndex >= 0 && renderIndex >= 0)
                SetInt(props, Pid.DeviceIndexes, (renderIndex << 16) | (captureIndex & 0xFFFF));

            // Output: 16 kHz, mono, 16-bit PCM.
            var wfx = new WaveFormatEx
            {
                wFormatTag = 1,
                nChannels = 1,
                nSamplesPerSec = AudioFormats.InputRate,
                wBitsPerSample = 16,
                nBlockAlign = 2,
                nAvgBytesPerSec = AudioFormats.InputRate * 2,
                cbSize = 0,
            };
            pbFormat = Marshal.AllocCoTaskMem(Marshal.SizeOf<WaveFormatEx>());
            Marshal.StructureToPtr(wfx, pbFormat, false);
            var mt = new DmoMediaType
            {
                majortype = Guids.MEDIATYPE_Audio,
                subtype = Guids.MEDIASUBTYPE_PCM,
                bFixedSizeSamples = 1,
                bTemporalCompression = 0,
                lSampleSize = 2,
                formattype = Guids.FORMAT_WaveFormatEx,
                pUnk = IntPtr.Zero,
                cbFormat = (uint)Marshal.SizeOf<WaveFormatEx>(),
                pbFormat = pbFormat,
            };
            Check(media.SetOutputType(0, ref mt, 0), "SetOutputType");
            Check(media.AllocateStreamingResources(), "AllocateStreamingResources");

            buffer = new NativeMediaBuffer(AudioFormats.InputRate * 2); // 1 s

            timeBeginPeriod(1);
            timerSet = true;
            _chunker.Reset();
            _started.Set();

            while (_running)
            {
                uint status;
                do
                {
                    buffer.SetLength(0);
                    var output = new DmoOutputDataBuffer { pBuffer = buffer.Pointer };
                    int hr = media.ProcessOutput(0, 1, ref output, out _);
                    if (hr < 0) Check(hr, "ProcessOutput");
                    status = output.dwStatus;
                    _calls++; _lastHr = hr; _lastStatus = status;
                    int len = buffer.Length;
                    if (len > 0)
                    {
                        _dataCalls++;
                        var data = buffer.Span(len);
                        _chunker.Push(data, f => FrameAvailable?.Invoke(f));
                    }
                } while (_running && (status & DMO_OUTPUT_DATA_BUFFERF_INCOMPLETE) != 0);

                Thread.Sleep(5);
            }
        }
        catch (Exception ex)
        {
            if (!_started.IsSet)
            {
                _startError = ex;
                _started.Set();
            }
            else
            {
                Failed?.Invoke(ex);
            }
        }
        finally
        {
            _running = false;
            if (timerSet) timeEndPeriod(1);
            try { (dmo as IMediaObject)?.FreeStreamingResources(); } catch { }
            if (pbFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(pbFormat);
            if (dmo is not null) Marshal.FinalReleaseComObject(dmo);
            buffer?.Dispose();
        }
    }

    private static void SetInt(IPropertyStore props, int pid, int value)
    {
        var key = new PropertyKey { fmtid = Guids.MFPKEY_WMAAECMA, pid = pid };
        var pv = new PropVariant { vt = 3 /* VT_I4 */, intValue = value };
        Check(props.SetValue(ref key, ref pv), $"SetValue(pid {pid})");
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what} mislukt (0x{hr:X8})", hr);
    }

    private const uint DMO_OUTPUT_DATA_BUFFERF_INCOMPLETE = 0x01000000;

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

    // ---------------------------------------------------------------- COM interop

    private static class Guids
    {
        public static readonly Guid CLSID_CWMAudioAEC = new("745057C7-F353-4F2D-A7EE-58434477730E");
        public static readonly Guid MFPKEY_WMAAECMA = new("6F52C567-0360-4BD2-9617-CCBF1421C939");
        public static readonly Guid MEDIATYPE_Audio = new("73647561-0000-0010-8000-00AA00389B71");
        public static readonly Guid MEDIASUBTYPE_PCM = new("00000001-0000-0010-8000-00AA00389B71");
        public static readonly Guid FORMAT_WaveFormatEx = new("05589F81-C356-11CE-BF01-00AA0055595A");
    }

    private static class Pid
    {
        // PID_FIRST_USABLE (2) + offset, see wmcodecdsp.h
        public const int SystemMode = 2;
        public const int DeviceIndexes = 4;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public int nSamplesPerSec;
        public int nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DmoMediaType
    {
        public Guid majortype;
        public Guid subtype;
        public int bFixedSizeSamples;
        public int bTemporalCompression;
        public uint lSampleSize;
        public Guid formattype;
        public IntPtr pUnk;
        public uint cbFormat;
        public IntPtr pbFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DmoOutputDataBuffer
    {
        public IntPtr pBuffer;
        public uint dwStatus;
        public long rtTimestamp;
        public long rtTimelength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public int pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public int intValue;
    }

    [ComImport, Guid("D8AD0F58-5494-4102-97C5-EC798E59BCF4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMediaObject
    {
        [PreserveSig] int GetStreamCount(out int inputs, out int outputs);
        [PreserveSig] int GetInputStreamInfo(int index, out int flags);
        [PreserveSig] int GetOutputStreamInfo(int index, out int flags);
        [PreserveSig] int GetInputType(int index, int typeIndex, IntPtr pmt);
        [PreserveSig] int GetOutputType(int index, int typeIndex, IntPtr pmt);
        [PreserveSig] int SetInputType(int index, IntPtr pmt, int flags);
        [PreserveSig] int SetOutputType(int index, ref DmoMediaType pmt, int flags);
        [PreserveSig] int GetInputCurrentType(int index, IntPtr pmt);
        [PreserveSig] int GetOutputCurrentType(int index, IntPtr pmt);
        [PreserveSig] int GetInputSizeInfo(int index, out int size, out int lookahead, out int alignment);
        [PreserveSig] int GetOutputSizeInfo(int index, out int size, out int alignment);
        [PreserveSig] int GetInputMaxLatency(int index, out long latency);
        [PreserveSig] int SetInputMaxLatency(int index, long latency);
        [PreserveSig] int Flush();
        [PreserveSig] int Discontinuity(int index);
        [PreserveSig] int AllocateStreamingResources();
        [PreserveSig] int FreeStreamingResources();
        [PreserveSig] int GetInputStatus(int index, out int flags);
        [PreserveSig] int ProcessInput(int index, IntPtr buffer, int flags, long timestamp, long timelength);
        [PreserveSig] int ProcessOutput(int flags, int count, ref DmoOutputDataBuffer buffers, out int status);
        [PreserveSig] int Lock(int lockFlag);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    /// <summary>
    /// Native IMediaBuffer implementation (hand-built COM vtable). A managed COM-callable wrapper
    /// does not work here: .NET cannot export a type library for it, which made ProcessOutput fail.
    /// </summary>
    private sealed unsafe class NativeMediaBuffer : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Obj
        {
            public IntPtr VTable;
            public byte* Data;
            public uint Max;
            public uint Length;
            public int RefCount;
        }

        private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
        private static readonly Guid IID_IMediaBuffer = new("59EFF8B9-938C-4A26-82F2-95CB84CDC837");
        private static readonly IntPtr VTable = CreateVTable();
        private Obj* _obj;

        public NativeMediaBuffer(int maxLength)
        {
            _obj = (Obj*)NativeMemory.AllocZeroed((nuint)sizeof(Obj));
            _obj->VTable = VTable;
            _obj->Data = (byte*)NativeMemory.Alloc((nuint)maxLength);
            _obj->Max = (uint)maxLength;
            _obj->RefCount = 1;
        }

        public IntPtr Pointer => (IntPtr)_obj;
        public int Length => (int)_obj->Length;
        public void SetLength(int length) => _obj->Length = (uint)length;
        public ReadOnlySpan<byte> Span(int length) => new(_obj->Data, length);

        private static IntPtr CreateVTable()
        {
            var v = (IntPtr*)NativeMemory.Alloc((nuint)(6 * sizeof(IntPtr)));
            v[0] = (IntPtr)(delegate* unmanaged<Obj*, Guid*, IntPtr*, int>)&QueryInterface;
            v[1] = (IntPtr)(delegate* unmanaged<Obj*, uint>)&AddRef;
            v[2] = (IntPtr)(delegate* unmanaged<Obj*, uint>)&Release;
            v[3] = (IntPtr)(delegate* unmanaged<Obj*, uint, int>)&SetLengthNative;
            v[4] = (IntPtr)(delegate* unmanaged<Obj*, uint*, int>)&GetMaxLength;
            v[5] = (IntPtr)(delegate* unmanaged<Obj*, byte**, uint*, int>)&GetBufferAndLength;
            return (IntPtr)v;
        }

        [UnmanagedCallersOnly]
        private static int QueryInterface(Obj* self, Guid* riid, IntPtr* ppv)
        {
            if (*riid == IID_IUnknown || *riid == IID_IMediaBuffer)
            {
                *ppv = (IntPtr)self;
                Interlocked.Increment(ref self->RefCount);
                return 0;
            }
            *ppv = IntPtr.Zero;
            return unchecked((int)0x80004002); // E_NOINTERFACE
        }

        // Lifetime is owned by the managed wrapper; the count is only tracked, never used to free.
        [UnmanagedCallersOnly]
        private static uint AddRef(Obj* self) => (uint)Interlocked.Increment(ref self->RefCount);

        [UnmanagedCallersOnly]
        private static uint Release(Obj* self) => (uint)Math.Max(0, Interlocked.Decrement(ref self->RefCount));

        [UnmanagedCallersOnly]
        private static int SetLengthNative(Obj* self, uint length)
        {
            if (length > self->Max) return unchecked((int)0x80070057); // E_INVALIDARG
            self->Length = length;
            return 0;
        }

        [UnmanagedCallersOnly]
        private static int GetMaxLength(Obj* self, uint* max)
        {
            if (max == null) return unchecked((int)0x80004003); // E_POINTER
            *max = self->Max;
            return 0;
        }

        [UnmanagedCallersOnly]
        private static int GetBufferAndLength(Obj* self, byte** buffer, uint* length)
        {
            if (buffer == null && length == null) return unchecked((int)0x80004003);
            if (buffer != null) *buffer = self->Data;
            if (length != null) *length = self->Length;
            return 0;
        }

        public void Dispose()
        {
            if (_obj == null) return;
            NativeMemory.Free(_obj->Data);
            NativeMemory.Free(_obj);
            _obj = null;
        }
    }
}
