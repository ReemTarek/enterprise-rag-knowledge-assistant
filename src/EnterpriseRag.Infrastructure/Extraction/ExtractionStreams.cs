using EnterpriseRag.Application.Common;
using EnterpriseRag.Domain.Documents;

namespace EnterpriseRag.Infrastructure.Extraction;

internal static class ExtractionStreams
{
    /// <summary>
    /// The content as a seekable stream, buffering at most <paramref name="maxBytes"/> (one more byte means the file is over
    /// the limit and extraction fails). ZIP and PDF parsers need random access; buffering here keeps that bounded.
    /// </summary>
    public static Stream Seekable(Stream content, long maxBytes, CancellationToken ct)
    {
        if (content.CanSeek)
        {
            if (content.Length > maxBytes)
            {
                throw new DocumentProcessingException(FailureReasonCodes.ExtractionFailed);
            }

            content.Position = 0;
            return content;
        }

        return new MemoryStream(ReadAll(content, maxBytes, ct), writable: false);
    }

    public static byte[] ReadAll(Stream content, long maxBytes, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81_920];
        int read;
        while ((read = content.Read(chunk, 0, chunk.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (buffer.Length + read > maxBytes)
            {
                throw new DocumentProcessingException(FailureReasonCodes.ExtractionFailed);
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
