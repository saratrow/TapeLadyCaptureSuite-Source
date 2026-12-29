using System.Diagnostics;
using System.Threading.Channels;

namespace TapeLadyCaptureSuite.Services;

internal sealed record EncodedPreviewFrame(byte[] Bytes, long Timestamp);

internal static class JpegPreviewPipe
{
    public static async Task ReadAsync(
        Stream stream, ChannelWriter<EncodedPreviewFrame> frames,
        Action invalidFrame, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var jpeg = new MemoryStream();
        bool collecting = false;
        int previous = -1;
        while (!cancellationToken.IsCancellationRequested)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (count == 0) break;
            for (int index = 0; index < count; index++)
            {
                byte current = buffer[index];
                if (!collecting)
                {
                    if (previous == 0xff && current == 0xd8)
                    {
                        collecting = true;
                        jpeg.SetLength(0);
                        jpeg.WriteByte(0xff);
                        jpeg.WriteByte(0xd8);
                    }
                    previous = current;
                    continue;
                }

                jpeg.WriteByte(current);
                if (jpeg.Length > 4 * 1024 * 1024)
                {
                    invalidFrame();
                    collecting = false;
                    jpeg.SetLength(0);
                }
                else if (previous == 0xff && current == 0xd9)
                {
                    frames.TryWrite(new EncodedPreviewFrame(jpeg.ToArray(), Stopwatch.GetTimestamp()));
                    collecting = false;
                    jpeg.SetLength(0);
                }
                previous = current;
            }
        }
    }
}
