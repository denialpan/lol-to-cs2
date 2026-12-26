using System.Runtime.InteropServices;

namespace LeagueVfxViewer.Services;

// XAudio2 is supplied by Windows 10+. Volume belongs to this preview voice only.
// The COM and voice method slots below follow the Windows SDK xaudio2.h ABI.
internal sealed unsafe class AudioPreviewPlayer : IDisposable
{
    private nint _engine, _master, _voice;
    private GCHandle _samples;

    [DllImport("xaudio2_9.dll", ExactSpelling = true)]
    private static extern int XAudio2Create(out nint engine, uint flags, uint processor);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormat
    {
        public ushort Format, Channels;
        public uint Rate, BytesPerSecond;
        public ushort BlockAlign, Bits, Extra;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct AudioBuffer
    {
        public uint Flags, Size;
        public byte* Data;
        public uint PlayBegin, PlayLength, LoopBegin, LoopLength, LoopCount;
        public nint Context;
    }

    private static nint* Methods(nint instance) => *(nint**)instance;

    public void Play(byte[] wave, bool loop, double volume)
    {
        Stop();
        var samples = AudioDecoder.Samples(wave);
        var channels = BitConverter.ToUInt16(wave, 22);
        var rate = BitConverter.ToUInt32(wave, 24);
        var format = new WaveFormat
        {
            Format = 1, Channels = channels, Rate = rate, BytesPerSecond = rate * channels * 2,
            BlockAlign = (ushort)(channels * 2), Bits = 16
        };
        try
        {
            if (_engine == 0)
            {
                Marshal.ThrowExceptionForHR(XAudio2Create(out _engine, 0, 1));
                var createMaster = (delegate* unmanaged[Stdcall]<nint, nint*, uint, uint, uint, nint, nint, int, int>)Methods(_engine)[7];
                nint master;
                Marshal.ThrowExceptionForHR(createMaster(_engine, &master, 0, 0, 0, 0, 0, 6));
                _master = master;
            }
            var createSource = (delegate* unmanaged[Stdcall]<nint, nint*, WaveFormat*, uint, float, nint, nint, nint, int>)Methods(_engine)[5];
            nint source;
            Marshal.ThrowExceptionForHR(createSource(_engine, &source, &format, 0, 2, 0, 0, 0));
            _voice = source;
            SetVolume(volume);
            // SubmitSourceBuffer borrows the PCM data until DestroyVoice returns.
            _samples = GCHandle.Alloc(wave, GCHandleType.Pinned);
            fixed (byte* data = samples)
            {
                var buffer = new AudioBuffer { Flags = 0x40, Size = (uint)samples.Length, Data = data, LoopCount = loop ? 255u : 0 };
                var submit = (delegate* unmanaged[Stdcall]<nint, AudioBuffer*, nint, int>)Methods(_voice)[21];
                Marshal.ThrowExceptionForHR(submit(_voice, &buffer, 0));
            }
            var start = (delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Methods(_voice)[19];
            Marshal.ThrowExceptionForHR(start(_voice, 0, 0));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void SetPaused(bool paused)
    {
        if (_voice == 0) return;
        var change = (delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Methods(_voice)[paused ? 20 : 19];
        Marshal.ThrowExceptionForHR(change(_voice, 0, 0));
    }

    public void SetVolume(double volume)
    {
        if (_voice == 0) return;
        var setVolume = (delegate* unmanaged[Stdcall]<nint, float, uint, int>)Methods(_voice)[12];
        Marshal.ThrowExceptionForHR(setVolume(_voice, (float)Math.Clamp(volume, 0, 1), 0));
    }

    private static void DestroyVoice(ref nint voice)
    {
        if (voice == 0) return;
        var destroy = (delegate* unmanaged[Stdcall]<nint, void>)Methods(voice)[18];
        destroy(voice);
        voice = 0;
    }

    public void Stop()
    {
        DestroyVoice(ref _voice);
        if (_samples.IsAllocated) _samples.Free();
    }

    public void Dispose()
    {
        Stop();
        DestroyVoice(ref _master);
        if (_engine != 0) Marshal.Release(_engine);
        _engine = 0;
    }
}
