using System.Net;
using System.Text.Json;

namespace HandyPlaylistPlayer.Devices.HandyApi;

/// <summary>
/// A command the Handy API refused. The API reports device errors (not connected, timeout, play failed) as
/// HTTP 200 with an "error" object, so the status code alone does not show whether a command worked.
/// </summary>
public sealed class HandyApiException : Exception
{
    /// <summary>True when the device or the server cannot be reached, so commands do not arrive.</summary>
    public bool IsDeviceUnreachable { get; }

    /// <summary>The server itself says that the device is not connected.</summary>
    public bool IsDeviceOffline { get; private init; }

    /// <summary>The device is there but does not take this command, for example a script that it cannot download.</summary>
    public bool IsRefused { get; private init; }

    /// <summary>The HTTP status, when the server answered with an error status and no reason.</summary>
    public HttpStatusCode? Status { get; private init; }

    private HandyApiException(string message, bool isDeviceUnreachable) : base(message)
        => IsDeviceUnreachable = isDeviceUnreachable;

    /// <summary>Returns the error in <paramref name="response"/>, or null when the command succeeded.</summary>
    public static HandyApiException? FromResponse(HttpResponseMessage response, string body)
    {
        if (body.Contains("\"error\"", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("error", out var error)
                    && error.ValueKind == JsonValueKind.Object)
                {
                    var code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out var value) ? value : 0;
                    var text = error.TryGetProperty("message", out var m) ? m.ToString()
                        : error.TryGetProperty("name", out var n) ? n.ToString() : "no details";
                    var offline = error.TryGetProperty("connected", out var con) && con.ValueKind == JsonValueKind.False;
                    // 1001/1002: device timeout and device not connected.
                    offline |= code is 1001 or 1002;
                    // A busy or broken server can also give a reason, but the device has refused nothing.
                    if (!offline && (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500))
                        return OfStatus(response.StatusCode, $": {text}");
                    return new HandyApiException($"Handy error {code}: {text}", offline) { IsDeviceOffline = offline, IsRefused = !offline };
                }
            }
            catch (JsonException) { /* not an API error body — judge by status code */ }
        }

        return response.IsSuccessStatusCode ? null : OfStatus(response.StatusCode, "");
    }

    private static HandyApiException OfStatus(HttpStatusCode status, string reason) =>
        new($"Handy server returned HTTP {(int)status}{reason}", isDeviceUnreachable: status != HttpStatusCode.TooManyRequests) { Status = status };
}

/// <summary>Why a connect failed, so that the user is told what to check.</summary>
public enum HandyConnectProblem
{
    None,
    DeviceOffline,
    NoInternet,
    TooManyRequests,
    ServerProblem,
}
