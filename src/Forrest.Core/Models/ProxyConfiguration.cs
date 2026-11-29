using System.Net;
using System.Text.Json.Serialization;

namespace Forrest.Core.Models;

/// <summary>
/// Network proxy settings attached to a download or global configuration.
/// </summary>
public sealed record ProxyConfiguration
{
    public ProxyType Type { get; init; } = ProxyType.System;
    public string? Host { get; init; }
    public int? Port { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }

    /// <summary>
    /// Creates an <see cref="IWebProxy"/> instance matching this configuration, or null when system/no proxy applies.
    /// </summary>
    [JsonIgnore]
    public bool RequiresCustomProxy => Type is ProxyType.Http or ProxyType.Https or ProxyType.Socks5;

    public IWebProxy? CreateWebProxy()
    {
        if (!RequiresCustomProxy)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(Host))
        {
            throw new InvalidOperationException($"Proxy host is required for proxy type {Type}.");
        }

        int port = Port ?? Type switch
        {
            ProxyType.Http => 8080,
            ProxyType.Https => 8443,
            ProxyType.Socks5 => 1080,
            _ => throw new ArgumentOutOfRangeException(nameof(Type), Type, "Unsupported proxy type.")
        };

        string scheme = Type switch
        {
            ProxyType.Http => "http",
            ProxyType.Https => "https",
            ProxyType.Socks5 => "socks5",
            _ => throw new ArgumentOutOfRangeException(nameof(Type), Type, "Unsupported proxy type.")
        };

        var uri = new Uri($"{scheme}://{Host.Trim()}:{port}");
        ICredentials? credentials = !string.IsNullOrEmpty(Username)
            ? new NetworkCredential(Username, Password ?? string.Empty)
            : null;

        return new WebProxy(uri, BypassOnLocal: false, BypassList: null, Credentials: credentials);
    }
}
