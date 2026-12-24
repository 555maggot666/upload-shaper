using System.IO.Pipelines;
using Jellyfin.Plugin.UploadShaper.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.UploadShaper.Middleware;

/// <summary>
/// Response body of a download request. At the first write it decides whether this is a remote file download;
/// if so it writes in small pieces and lets the <see cref="DownloadThrottle"/> pace them. Status and headers are never touched.
/// <see cref="Writer"/> is not paced: the download endpoint sends files through <see cref="SendFileAsync"/> only.
/// </summary>
internal sealed class ThrottledResponseBody : Stream, IHttpResponseBodyFeature
{
    private const int ChunkBytes = 16 * 1024;

    private readonly HttpContext _context;
    private readonly IHttpResponseBodyFeature _inner;
    private readonly Action<Exception> _logFailure;
    private bool _decided;
    private DownloadThrottle? _throttle;
    private DownloadThrottle.Download? _download;
    private DownloadThrottle? _failureReportedTo;

    public ThrottledResponseBody(HttpContext context, IHttpResponseBodyFeature inner, Action<Exception> logFailure)
    {
        _context = context;
        _inner = inner;
        _logFailure = logFailure;
    }

    Stream IHttpResponseBodyFeature.Stream => this;

    public PipeWriter Writer => _inner.Writer;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public void DisableBuffering() => _inner.DisableBuffering();

    public Task StartAsync(CancellationToken cancellationToken = default) => _inner.StartAsync(cancellationToken);

    public Task CompleteAsync() => _inner.CompleteAsync();

    public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
    {
        Decide();
        return _download is null
            ? _inner.SendFileAsync(path, offset, count, cancellationToken)
            : SendFileFallback.SendFileAsync(this, path, offset, count, cancellationToken);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Decide();
        if (_download is null || buffer.IsEmpty)
        {
            await _inner.Stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Ends a wait when the client is gone, also if the caller passed no token.
        var aborted = cancellationToken.CanBeCanceled ? cancellationToken : _context.RequestAborted;
        while (!buffer.IsEmpty)
        {
            var piece = buffer[..Math.Min(buffer.Length, ChunkBytes)];
            try
            {
                await _throttle!.WaitAsync(_download, piece.Length, aborted).ConfigureAwait(false);
            }
            catch (Exception ex) when (!aborted.IsCancellationRequested)
            {
                ReportFailure();
                _logFailure(ex);
            }

            await _inner.Stream.WriteAsync(piece, cancellationToken).ConfigureAwait(false);
            try
            {
                _throttle!.Record(_download, piece.Length);
            }
            catch (Exception ex)
            {
                _logFailure(ex);
            }

            buffer = buffer[piece.Length..];
        }
    }

    // Synchronous writes are not paced: that would block a thread.
    public override void Write(byte[] buffer, int offset, int count) => _inner.Stream.Write(buffer, offset, count);

    public override void Flush() => _inner.Stream.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.Stream.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>The request is over.</summary>
    public void Release()
    {
        _failureReportedTo?.EndFailure();
        _failureReportedTo = null;
        _download?.Dispose();
    }

    private void Decide()
    {
        if (_decided)
        {
            return;
        }

        _decided = true;
        try
        {
            if (_context.Response.StatusCode is not (StatusCodes.Status200OK or StatusCodes.Status206PartialContent)
                || _context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is not { ControllerName: "Library", ActionName: "GetDownload" })
            {
                return;
            }

            if (_context.RequestServices.GetRequiredService<IJellyfinLookup>().IsRemote(_context.ClientAddress()))
            {
                _throttle = _context.RequestServices.GetRequiredService<DownloadThrottle>();
                _download = _throttle.Open(Describe());
            }
        }
        catch (Exception ex)
        {
            ReportFailure();
            _logFailure(ex);
        }
    }

    // Must not throw: a download with odd headers or an odd path is limited all the same.
    private DownloadInfo Describe()
    {
        var response = _context.Response;
        long offset = 0;
        long? total = null;
        if (response.StatusCode == StatusCodes.Status200OK)
        {
            // Missing when the response is compressed.
            total = response.ContentLength;
        }
        else if (ContentRangeHeaderValue.TryParse(response.Headers.ContentRange.ToString(), out var range) && range.From is { } from)
        {
            (offset, total) = (from, range.Length);
        }

        // The segment before "Download".
        var itemId = Guid.Empty;
        if (_context.Request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) is [.., var segment, _])
        {
            _ = Guid.TryParse(segment, out itemId);
        }

        // Requests without a user (API key) share one group.
        var user = _context.User;
        return new DownloadInfo(user.JellyfinUserId() ?? Guid.Empty, itemId, user.JellyfinDevice(), user.JellyfinClient(), offset, total);
    }

    // Only for the status page; must never break the download. Counted once per request, until Release.
    private void ReportFailure()
    {
        if (_failureReportedTo is not null)
        {
            return;
        }

        try
        {
            var throttle = _context.RequestServices.GetRequiredService<DownloadThrottle>();
            throttle.BeginFailure(_download);
            _failureReportedTo = throttle;
        }
        catch (Exception ex)
        {
            _logFailure(ex);
        }
    }
}
