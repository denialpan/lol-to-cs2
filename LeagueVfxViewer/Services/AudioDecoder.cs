using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using NVorbis;
using Ww2Ogg.Core;

namespace LeagueVfxViewer.Services;

public static class AudioDecoder
{
    private const int MaxWaveBytes = 512 * 1024 * 1024;

    public static async Task<byte[]> DecodeAsync(AudioClip clip, byte[] input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (clip.Format == 1 && input.Length >= 36 && BitConverter.ToUInt16(input, 34) == 16 && clip.Channels is 1 or 2)
        {
            ValidateWave(input);
            return input;
        }
        if (clip.Format == 0xffff)
        {
            // League uses the aoTuV packed Vorbis codebooks. Older encoders can
            // use the default set. Validate by decoding, not just writing Ogg.
            try { return DecodeWem(input, CodebookLibrary.AoTuV, token); }
            catch (Exception ex) when (ex is WemException or InvalidDataException or EndOfStreamException)
            {
                token.ThrowIfCancellationRequested();
                return DecodeWem(input, CodebookLibrary.Default, token);
            }
        }
        if (clip.Extension == ".ogg" && input.AsSpan().IndexOf("\u0001vorbis"u8) >= 0)
        {
            using var ogg = new MemoryStream(input, writable: false);
            return DecodeVorbis(ogg, token);
        }
        return await DecodeOtherAsync(input, token);
    }

    private static byte[] DecodeWem(byte[] input, CodebookLibrary codebooks, CancellationToken token)
    {
        using var source = new MemoryStream(input, writable: false);
        using var ogg = new MemoryStream();
        new WwiseRiffVorbis(source, codebooks).GenerateOgg(ogg);
        token.ThrowIfCancellationRequested();
        ogg.Position = 0;
        return DecodeVorbis(ogg, token);
    }

    private static byte[] DecodeVorbis(Stream ogg, CancellationToken token)
    {
        using var reader = new VorbisReader(ogg, false);
        int channels = reader.Channels, rate = reader.SampleRate;
        if (channels is < 1 or > 8 || rate is <= 0 or > 384000)
            throw new InvalidDataException("Unsupported Vorbis channel count or sample rate.");
        int outputChannels = Math.Min(channels, 2);
        var samples = new float[4096 * channels];
        var pcm = new short[4096 * outputChannels];
        using var wave = new MemoryStream();
        wave.Position = 44;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = reader.ReadSamples(samples, 0, samples.Length);
            if (count == 0) break;
            if (reader.Channels != channels || reader.SampleRate != rate || count % channels != 0)
                throw new InvalidDataException("The Vorbis format changed during decoding.");
            int written = 0;
            if (channels <= 2)
            {
                for (int i = 0; i < count; i++) pcm[written++] = Pcm16(samples[i]);
            }
            else
            {
                for (int i = 0; i < count; i += channels)
                {
                    var (left, right) = Downmix(samples.AsSpan(i, channels));
                    pcm[written++] = Pcm16(left);
                    pcm[written++] = Pcm16(right);
                }
            }
            if (wave.Position + written * 2 > MaxWaveBytes) throw new InvalidDataException("Decoded clip exceeds 512 MB.");
            wave.Write(MemoryMarshal.AsBytes(pcm.AsSpan(0, written)));
        }
        return CompleteWave(wave, rate, outputChannels);
    }

    private static short Pcm16(float value) => (short)Math.Clamp(MathF.Round(value * 32768f), short.MinValue, short.MaxValue);

    private static (float, float) Downmix(ReadOnlySpan<float> s)
    {
        // Vorbis order differs from WAV. Mix the center equally, keep surrounds
        // on their own side and omit the dedicated low-frequency channel.
        const float gain = .70710678f;
        if (s.Length == 4) return ((s[0] + gain * s[2]) / (1 + gain), (s[1] + gain * s[3]) / (1 + gain));
        float left = s[0] + gain * s[1], right = s[2] + gain * s[1], weight = 1 + gain;
        if (s.Length >= 5) { left += gain * s[3]; right += gain * s[4]; weight += gain; }
        if (s.Length == 7) { left += .5f * s[5]; right += .5f * s[5]; weight += .5f; }
        if (s.Length == 8) { left += gain * s[5]; right += gain * s[6]; weight += gain; }
        return (left / weight, right / weight);
    }

    private static byte[] CompleteWave(MemoryStream stream, int rate, int channels)
    {
        int size = checked((int)stream.Length - 44);
        if (size <= 0 || size % (channels * 2) != 0) throw new InvalidDataException("Empty or incomplete decoded audio.");
        stream.Position = 0;
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(size + 36);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(rate);
        writer.Write(rate * channels * 2);
        writer.Write((short)(channels * 2));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(size);
        return stream.ToArray();
    }

    // Keep the existing optional FFmpeg support for non-Vorbis formats, using
    // pipes in both directions so even these previews leave no temporary files.
    private static async Task<byte[]> DecodeOtherAsync(byte[] input, CancellationToken token)
    {
        var executable = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(Path.IsPathFullyQualified).Select(path => Path.Combine(path, "ffmpeg.exe")).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("This audio format requires FFmpeg on PATH.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { "-nostdin", "-v", "error", "-i", "pipe:0", "-vn", "-ar", "44100", "-ac", "2", "-f", "s16le", "pipe:1" }
        };
        using var process = Process.Start(start) ?? throw new IOException("Cannot start FFmpeg.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        var errors = process.StandardError.ReadToEndAsync();
        using var wave = new MemoryStream();
        wave.Position = 44;
        async Task Send()
        {
            await using var pipe = process.StandardInput.BaseStream;
            await pipe.WriteAsync(input, limit.Token);
        }
        var send = Send();
        try
        {
            var buffer = new byte[65536];
            int count;
            while ((count = await process.StandardOutput.BaseStream.ReadAsync(buffer, limit.Token)) > 0)
            {
                if (wave.Position + count > MaxWaveBytes) throw new InvalidDataException("Decoded clip exceeds 512 MB.");
                wave.Write(buffer, 0, count);
            }
            await process.WaitForExitAsync(limit.Token);
            if (process.ExitCode != 0) throw new InvalidDataException((await errors).Trim());
            await send;
            return CompleteWave(wave, 44100, 2);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("Audio decoding timed out.");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await send.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public static TimeSpan ValidateWave(ReadOnlySpan<byte> wave)
    {
        var samples = Samples(wave);
        return TimeSpan.FromSeconds((double)samples.Length / (2 * BitConverter.ToUInt16(wave[22..])) / BitConverter.ToInt32(wave[24..]));
    }

    internal static ReadOnlySpan<byte> Samples(ReadOnlySpan<byte> wave)
    {
        if (wave.Length < 44 || !wave.StartsWith("RIFF"u8) || !wave.Slice(8, 8).SequenceEqual("WAVEfmt "u8) ||
            BitConverter.ToUInt16(wave[20..]) != 1 || BitConverter.ToUInt16(wave[34..]) != 16 ||
            BitConverter.ToUInt16(wave[22..]) is not (1 or 2) || BitConverter.ToInt32(wave[24..]) <= 0)
            throw new InvalidDataException("Expected a 16-bit mono or stereo PCM WAV.");
        var stride = 2 * BitConverter.ToUInt16(wave[22..]);
        for (int pos = 12; pos <= wave.Length - 8;)
        {
            int size = BitConverter.ToInt32(wave[(pos + 4)..]);
            if (size < 0 || size > wave.Length - pos - 8) break;
            if (wave.Slice(pos, 4).SequenceEqual("data"u8) && size > 0 && size % stride == 0)
                return wave.Slice(pos + 8, size);
            pos += 8 + size + (size & 1);
        }
        throw new InvalidDataException("The decoded WAV is empty or incomplete.");
    }

    public static string Save(string destination, string relative, byte[] wave)
    {
        ValidateWave(wave);
        var path = Path.Combine(destination, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, wave);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
        return path;
    }
}
