namespace JevSharp.Tests.Support;

/// <summary>An in-memory Jev client that captures requests and returns programmed responses.</summary>
internal sealed class FakeJevClient(Func<JevRequest, JevResponse> respond) : IJevClient
{
    internal List<JevRequest> Requests { get; } = [];
    internal bool Disposed { get; private set; }

    /// <summary>Captures the request and returns the programmed response.</summary>
    public Task<JevResponse> EvaluateAsync(JevRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        return Task.FromResult(respond(request));
    }

    /// <summary>Tracks ownership.</summary>
    public void Dispose()
    {
        Disposed = true;
    }
}
