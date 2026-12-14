using System.Buffers.Binary;
using System.Diagnostics;
using SilkCodec.NET;
using ShiroBot.AiChatPlugin.Config;

namespace ShiroBot.AiChatPlugin.Resources;

/// <summary>Normalize voice messages to the WAV/MP3 formats accepted by input_audio.</summary>
internal static class AudioInput
{
    public static async Task<(byte[] Bytes, string Format)> NormalizeAsync(byte[] bytes, ResourcesSection config, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (bytes.Length == 0 || bytes.LongLength > config.MaxAudioBytes)
            throw new InvalidDataException("音频为空或超出大小限制");
        if (bytes.Length >= 12 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) && bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            return (bytes, "wav");
        if (bytes.AsSpan().StartsWith("ID3"u8) || bytes.Length >= 2 && bytes[0] == 0xff && (bytes[1] & 0xe6) == 0xe2)
            return (bytes, "mp3");

        var offset = bytes[0] == 2 ? 1 : 0;
        if (bytes.AsSpan(offset).StartsWith("#!SILK_V3"u8))
        {
            // Every packet contains at least one 20 ms frame. Bound packet count before decoding;
            // packets with multiple frames are checked again using the actual PCM length.
            var packets = 0;
            var cursor = offset + 9;
            while (cursor < bytes.Length)
            {
                ct.ThrowIfCancellationRequested();
                if (cursor + 2 > bytes.Length) throw new InvalidDataException("SILK 数据不完整");
                var length = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(cursor, 2));
                cursor += 2;
                if (length == -1 && cursor == bytes.Length) break;
                if (length <= 0 || cursor + length > bytes.Length) throw new InvalidDataException("SILK 数据不完整");
                cursor += length;
                if (++packets > Math.Clamp(config.MaxAudioSeconds, 1, 600) * 50)
                    throw new InvalidDataException("SILK 音频超出转换限制");
            }
            var pcm = await Task.Run(() => new SilkDecoder(new SilkDecoderOptions { SampleRate = 24000 }).Decode(bytes), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (pcm.Length + 44L > config.MaxAudioBytes || pcm.Length > Math.Clamp(config.MaxAudioSeconds, 1, 600) * 48000L)
                throw new InvalidDataException("SILK 音频超出转换限制");
            return (Wave(pcm), "wav");
        }

        return (await ConvertWithFfmpegAsync(bytes, config, ct).ConfigureAwait(false), "wav");
    }

    private static byte[] Wave(byte[] pcm)
    {
        using var stream = new MemoryStream(pcm.Length + 44);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8); writer.Write(pcm.Length + 36); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(24000);
        writer.Write(48000); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(pcm.Length); writer.Write(pcm);
        return stream.ToArray();
    }

    private static async Task<byte[]> ConvertWithFfmpegAsync(byte[] bytes, ResourcesSection config, CancellationToken ct)
    {
        var directory = Path.Combine(Path.GetTempPath(), "aichat-audio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        try
        {
            var input = Path.Combine(directory, "input");
            var output = Path.Combine(directory, "output.wav");
            await File.WriteAllBytesAsync(input, bytes, token).ConfigureAwait(false);
            var start = new ProcessStartInfo(config.AudioFfmpegPath)
            {
                UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true
            };
            foreach (var argument in new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-protocol_whitelist", "file,pipe",
                         "-i", input, "-vn", "-ac", "1", "-ar", "24000", "-c:a", "pcm_s16le",
                         "-t", (Math.Clamp(config.MaxAudioSeconds, 1, 600) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                         "-fs", (config.MaxAudioBytes + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), "-y", output })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 FFmpeg");
            // Drain diagnostics without retaining unbounded output from malformed media.
            var diagnostics = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
            try
            {
                await process.WaitForExitAsync(token).ConfigureAwait(false);
                await Task.WhenAll(diagnostics, stdout).ConfigureAwait(false);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            if (process.ExitCode != 0) throw new InvalidDataException("音频转换失败；格式不支持或文件损坏");
            var length = new FileInfo(output).Length;
            if (length <= 44 || length > config.MaxAudioBytes || length > Math.Clamp(config.MaxAudioSeconds, 1, 600) * 48000L + 100)
                throw new InvalidDataException("音频超出转换时长或大小限制");
            return await File.ReadAllBytesAsync(output, token).ConfigureAwait(false);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
