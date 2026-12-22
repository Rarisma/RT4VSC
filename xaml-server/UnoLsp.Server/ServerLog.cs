using OmniSharp.Extensions.LanguageServer.Protocol.Server;
using OmniSharp.Extensions.LanguageServer.Protocol.Window;

namespace UnoLsp.Server;

/// <summary>
/// The one place this server reports a swallowed exception.
///
/// Every handler here catches broadly on purpose: a malformed request or an unanticipated shape of
/// markup must degrade to "no answer", never to a failed request (which VS Code surfaces as an
/// error toast) or a downed process. That posture is right, but with an empty catch block it also
/// means a bug is completely invisible - the feature just silently stops working and there is
/// nothing anywhere to look at. Sending the exception to the client's <c>window/logMessage</c>
/// keeps the degradation intact while putting one line in the "Uno XAML Tools" output channel
/// (vscode-languageclient routes server window log messages there with no client-side code at all).
///
/// Null-safe and exception-safe by construction, because every call site is inside a catch block:
/// a null facade (a handler constructed outside a running server, as the tests do) and a transport
/// failure while logging both have to be non-events, or the logging would become the crash the
/// catch block existed to prevent.
/// </summary>
public static class ServerLog
{
    public static void Error(ILanguageServerFacade? server, string context, Exception exception)
    {
        try
        {
            server?.Window.LogError($"[uno-xaml-tools] {context}: {exception.GetType().Name}: {exception.Message}");
        }
        catch
        {
            // Logging a failure must never itself fail the operation that was already failing.
        }
    }
}
