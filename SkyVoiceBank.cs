using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace SkyCharacterStudio;

// Read only the FSB5 v1 stereo FADPCM layout present in the two Sky call banks.
// Format references: vgmstream/src/meta/fsb5.c and src/coding/fadpcm_decoder.c.
internal sealed record VoiceSample(string Path, string Name, long Offset, int Frames)
{
    internal const int Rate = 32000;
    private const int BlockFrames = 256;
    private const int ChannelBytes = 140;

    public static List<VoiceSample> Index(string path)
    {
        using var file = File.OpenRead(path);
        // FEV metadata precedes the sample bank. Do not retain the compressed banks.
        var prefix = new byte[Math.Min(file.Length, 1024 * 1024)];
        file.ReadExactly(prefix);
        int start = prefix.AsSpan().IndexOf("FSB5"u8);
        if (start < 0 || !prefix.AsSpan().StartsWith("RIFF"u8)) throw new InvalidDataException();
        using var reader = new BinaryReader(file);
        file.Position = start + 4;
        if (reader.ReadInt32() != 1) throw new InvalidDataException();
        int count = reader.ReadInt32(), headers = reader.ReadInt32(), names = reader.ReadInt32(), data = reader.ReadInt32();
        if (reader.ReadInt32() != 16 || count is <= 0 or > 10000 || headers < count * 8 ||
            names < count * 4 || data <= 0) throw new InvalidDataException();
        long table = start + 60L + headers;
        long audio = table + names;
        if (audio > prefix.Length || audio + data > file.Length) throw new InvalidDataException();
        var result = new List<VoiceSample>();
        file.Position = start + 60;
        for (int i = 0; i < count; i++)
        {
            ulong mode = reader.ReadUInt64();
            bool more = (mode & 1) != 0;
            bool customFormat = false;
            while (more)
            {
                if (file.Position + 4 > table) throw new InvalidDataException();
                uint extra = reader.ReadUInt32();
                more = (extra & 1) != 0;
                if ((extra >> 25) is 1 or 2) customFormat = true;
                file.Position += (extra >> 1) & 0xFFFFFF;
            }
            if (file.Position > table) throw new InvalidDataException();
            if (customFormat || ((mode >> 1) & 15) != 7 || ((mode >> 5) & 3) != 1) continue;
            int frames = (int)(mode >> 34);
            int relative = BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan((int)table + i * 4));
            if (relative < count * 4 || relative >= names) continue;
            var raw = prefix.AsSpan((int)table + relative, names - relative);
            int end = raw.IndexOf((byte)0);
            if (end is <= 0 or > 256 || !raw.StartsWith("Shout"u8)) continue;
            long offset = (long)((mode >> 7) & 0x7FFFFFF) * 32;
            if (frames is <= 0 or > Rate * 10 || frames % BlockFrames != 0 ||
                offset + frames / BlockFrames * 2 * ChannelBytes > data) continue;
            result.Add(new VoiceSample(path, Encoding.ASCII.GetString(raw[..end]), audio + offset, frames));
        }
        if (file.Position != table) throw new InvalidDataException();
        return result;
    }

    public byte[] Decode()
    {
        using var file = File.OpenRead(Path);
        file.Position = Offset;
        var pcm = new byte[Frames * 4];
        Span<byte> block = stackalloc byte[ChannelBytes];
        for (int frame = 0; frame < Frames; frame += BlockFrames)
            for (int channel = 0; channel < 2; channel++)
            {
                file.ReadExactly(block);
                DecodeChannel(block, pcm.AsSpan(frame * 4 + channel * 2));
            }
        return pcm;
    }

    private static void DecodeChannel(ReadOnlySpan<byte> block, Span<byte> pcm)
    {
        uint predictors = BinaryPrimitives.ReadUInt32LittleEndian(block);
        uint shifts = BinaryPrimitives.ReadUInt32LittleEndian(block[4..]);
        int previous = BinaryPrimitives.ReadInt16LittleEndian(block[8..]);
        int older = BinaryPrimitives.ReadInt16LittleEndian(block[10..]);
        for (int group = 0; group < 8; group++, shifts >>= 4, predictors >>= 4)
        {
            var (a, b) = ((predictors & 15) % 7) switch
            {
                1 => (60, 0), 2 => (122, 60), 3 => (115, 52), 4 => (98, 55), _ => (0, 0)
            };
            for (int j = 0; j < 32; j++)
            {
                int i = group * 32 + j;
                int packed = block[12 + i / 2] >> (4 * (i % 2));
                int residual = ((packed & 15) ^ 8) - 8;
                int value = ((residual << (6 + (int)(shifts & 15))) + a * previous - b * older) >> 6;
                older = previous;
                previous = Math.Clamp(value, short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(pcm[(4 * i)..], (short)previous);
            }
        }
    }
}
