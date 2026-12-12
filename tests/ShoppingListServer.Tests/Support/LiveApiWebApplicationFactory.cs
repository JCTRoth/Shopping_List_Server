namespace ShoppingListServer.Tests.Support;

/// <summary>
/// Hosts the API on a real Kestrel socket (a dynamic loopback port) instead of the
/// in-memory TestServer. Tests using this factory therefore exercise the same HTTP
/// stack a real client hits: TCP connection, routing, authentication and content
/// negotiation.
/// </summary>
public sealed class LiveApiWebApplicationFactory : TestWebApplicationFactory
{
    public LiveApiWebApplicationFactory()
    {
        // Port 0 lets the OS pick a free port; CreateClient() is bound to the
        // actual address once Kestrel has started.
        UseKestrel(0);
    }
}
