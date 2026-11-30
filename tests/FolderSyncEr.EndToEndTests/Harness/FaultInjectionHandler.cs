using System.Collections.Concurrent;
using System.Net;

namespace FolderSyncEr.EndToEndTests.Harness;

/// <summary>
/// DelegatingHandler injected into a client's HttpClient pipeline to deterministically
/// simulate offline mode, mid-upload drops, mid-download drops, transient 5xx errors,
/// and artificial latency without affecting the server or other clients.
/// </summary>
public sealed class FaultInjectionHandler : DelegatingHandler
{
    private readonly object _ruleLock = new();
    private readonly Queue<Func<HttpRequestMessage, Task<HttpResponseMessage>?>> _oneShotRules = new();

    private long? _abortNextUploadAfterBytes;
    private string? _abortUploadPathFilter;
    private long? _abortNextDownloadAfterBytes;

    public volatile bool IsOffline;
    public TimeSpan RequestDelay { get; set; } = TimeSpan.Zero;

    public ConcurrentQueue<(HttpMethod Method, string PathAndQuery, HttpStatusCode? StatusCode)> RequestLog { get; } = new();

    public void GoOffline() => IsOffline = true;
    public void GoOnline() => IsOffline = false;

    public void ClearRequestLog()
    {
        while (RequestLog.TryDequeue(out _)) { }
    }

    /// <summary>
    /// Causes the next upload (PUT/POST to api/files) whose URI matches <paramref name="pathContains"/>
    /// to fail mid-stream after <paramref name="maxBytes"/> have been read.
    /// </summary>
    public void AbortNextUploadAfterBytes(long maxBytes, string? pathContains = null)
    {
        lock (_ruleLock)
        {
            _abortNextUploadAfterBytes = maxBytes;
            _abortUploadPathFilter = pathContains;
        }
    }

    /// <summary>
    /// Causes the next file content download (/content) to fail mid-stream after
    /// <paramref name="maxBytes"/> have been read by the client.
    /// </summary>
    public void AbortNextDownloadAfterBytes(long maxBytes)
    {
        lock (_ruleLock)
        {
            _abortNextDownloadAfterBytes = maxBytes;
        }
    }

    /// <summary>
    /// Fails the next request matching <paramref name="predicate"/> with the given HTTP status code.
    /// </summary>
    public void FailNextRequestWithStatus(Func<HttpRequestMessage, bool> predicate, HttpStatusCode statusCode)
    {
        lock (_ruleLock)
        {
            _oneShotRules.Enqueue(req =>
            {
                if (!predicate(req)) return null;
                return Task.FromResult(new HttpResponseMessage(statusCode)
                {
                    RequestMessage = req,
                    Content = new StringContent($"Simulated {(int)statusCode} error")
                });
            });
        }
    }

    /// <summary>
    /// Fails the next request matching <paramref name="predicate"/> by throwing <paramref name="exception"/>.
    /// </summary>
    public void FailNextRequestWithException(Func<HttpRequestMessage, bool> predicate, Exception exception)
    {
        lock (_ruleLock)
        {
            _oneShotRules.Enqueue(req =>
            {
                if (!predicate(req)) return null;
                return Task.FromException<HttpResponseMessage>(exception);
            });
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var pathAndQuery = request.RequestUri?.PathAndQuery ?? string.Empty;

        if (RequestDelay > TimeSpan.Zero)
        {
            await Task.Delay(RequestDelay, cancellationToken);
        }

        if (IsOffline)
        {
            RequestLog.Enqueue((request.Method, pathAndQuery, null));
            throw new HttpRequestException("Simulated network offline.");
        }

        // Check one-shot failure rules
        Task<HttpResponseMessage>? intercepted = null;
        lock (_ruleLock)
        {
            if (_oneShotRules.Count > 0)
            {
                var remaining = new Queue<Func<HttpRequestMessage, Task<HttpResponseMessage>?>>();
                while (_oneShotRules.Count > 0)
                {
                    var rule = _oneShotRules.Dequeue();
                    if (intercepted == null)
                    {
                        var result = rule(request);
                        if (result != null)
                        {
                            intercepted = result;
                            continue;
                        }
                    }
                    remaining.Enqueue(rule);
                }
                while (remaining.Count > 0)
                    _oneShotRules.Enqueue(remaining.Dequeue());
            }
        }

        if (intercepted != null)
        {
            try
            {
                var resp = await intercepted;
                RequestLog.Enqueue((request.Method, pathAndQuery, resp.StatusCode));
                return resp;
            }
            catch
            {
                RequestLog.Enqueue((request.Method, pathAndQuery, null));
                throw;
            }
        }

        // Check mid-upload abort rule
        long? uploadAbortBytes = null;
        if ((request.Method == HttpMethod.Put || request.Method == HttpMethod.Post) &&
            pathAndQuery.Contains("api/files", StringComparison.OrdinalIgnoreCase) &&
            request.Content != null)
        {
            lock (_ruleLock)
            {
                if (_abortNextUploadAfterBytes.HasValue &&
                    (string.IsNullOrEmpty(_abortUploadPathFilter) ||
                     Uri.UnescapeDataString(pathAndQuery).Contains(_abortUploadPathFilter, StringComparison.OrdinalIgnoreCase)))
                {
                    uploadAbortBytes = _abortNextUploadAfterBytes.Value;
                    _abortNextUploadAfterBytes = null;
                    _abortUploadPathFilter = null;
                }
            }
        }

        if (uploadAbortBytes.HasValue && request.Content != null)
        {
            // Consume up to uploadAbortBytes from the outgoing stream to simulate partial transmission,
            // then abort with HttpRequestException (avoids ASP.NET Core TestServer in-memory pipe deadlock).
            await using var originalStream = await request.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[Math.Min(65536, Math.Max(1, uploadAbortBytes.Value))];
            long remaining = uploadAbortBytes.Value;
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(buffer.Length, remaining);
                var read = await originalStream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken);
                if (read == 0) break;
                remaining -= read;
            }

            RequestLog.Enqueue((request.Method, pathAndQuery, null));
            throw new HttpRequestException(
                "Simulated mid-upload network drop.",
                new IOException($"Connection reset after transmitting {uploadAbortBytes.Value - remaining} bytes."));
        }

        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, cancellationToken);
        }
        catch
        {
            RequestLog.Enqueue((request.Method, pathAndQuery, null));
            throw;
        }

        RequestLog.Enqueue((request.Method, pathAndQuery, response.StatusCode));

        // Check mid-download abort rule
        long? downloadAbortBytes = null;
        if (request.Method == HttpMethod.Get &&
            pathAndQuery.Contains("/content", StringComparison.OrdinalIgnoreCase) &&
            response.IsSuccessStatusCode)
        {
            lock (_ruleLock)
            {
                if (_abortNextDownloadAfterBytes.HasValue)
                {
                    downloadAbortBytes = _abortNextDownloadAfterBytes.Value;
                    _abortNextDownloadAfterBytes = null;
                }
            }
        }

        if (downloadAbortBytes.HasValue)
        {
            var originalRespStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var faultRespStream = new FaultingStream(originalRespStream, downloadAbortBytes.Value, "Simulated mid-download network drop");
            var wrappedContent = new StreamContent(faultRespStream);
            foreach (var header in response.Content.Headers)
            {
                if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    wrappedContent.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }
            response.Content = wrappedContent;
        }

        return response;
    }

    private sealed class FaultingStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _maxBytes;
        private readonly string _errorMessage;
        private long _bytesRead;

        public FaultingStream(Stream inner, long maxBytes, string errorMessage)
        {
            _inner = inner;
            _maxBytes = maxBytes;
            _errorMessage = errorMessage;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _bytesRead; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_bytesRead >= _maxBytes)
                throw new IOException(_errorMessage);

            var allowed = (int)Math.Min(count, _maxBytes - _bytesRead);
            var read = _inner.Read(buffer, offset, allowed);
            _bytesRead += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_bytesRead >= _maxBytes)
                throw new IOException(_errorMessage);

            var allowed = (int)Math.Min(buffer.Length, _maxBytes - _bytesRead);
            var read = await _inner.ReadAsync(buffer[..allowed], cancellationToken);
            _bytesRead += read;
            return read;
        }

        public override void Flush() => _inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
