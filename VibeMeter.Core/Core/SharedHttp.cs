using System.Net.Http;

namespace VibeMeter.Core;

/// <summary>
/// The transport every long-lived HTTP client in the app is built on.
/// </summary>
/// <remarks>
/// <para>
/// The default handler keeps a pooled connection for as long as the process runs. A tray app
/// outlives sleep, resume, Wi-Fi and VPN changes, and a connection opened before one of those
/// can look idle-but-healthy while nothing comes back on it: the request is written, and the
/// caller waits out its whole timeout. The fixes are the ones Microsoft recommends for a
/// long-lived <see cref="HttpClient"/>: cap a connection's age, drop idle ones quickly, and
/// bound the connect step separately from the request so a dead route fails fast.
/// </para>
/// <para>
/// One handler per client, not one shared by all: each client's timeout and redirect policy
/// stay its own, and a slow host cannot hold another host's connections.
/// </para>
/// </remarks>
public static class SharedHttp
{
    /// <summary>No connection is reused once it is this old, however healthy it looks.</summary>
    public static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMinutes(2);

    /// <summary>An idle connection is closed after this, well inside the one-minute poll.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The TCP and TLS setup alone. A route that is down fails here, not at the request timeout.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    public static SocketsHttpHandler CreateHandler(bool allowAutoRedirect = true, bool useProxy = true) => new()
    {
        PooledConnectionLifetime = ConnectionLifetime,
        PooledConnectionIdleTimeout = IdleTimeout,
        ConnectTimeout = ConnectTimeout,
        AllowAutoRedirect = allowAutoRedirect,
        UseProxy = useProxy,
    };

    /// <summary>A client on <see cref="CreateHandler"/>, which it owns.</summary>
    public static HttpClient CreateClient(TimeSpan timeout, bool allowAutoRedirect = true, bool useProxy = true) =>
        new(CreateHandler(allowAutoRedirect, useProxy), disposeHandler: true) { Timeout = timeout };

    /// <summary>
    /// Whether a failure is the kind a second attempt on a new connection can cure: a timeout
    /// or a transport error, never an answer from the server.
    /// </summary>
    public static bool IsTransient(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException;
}
