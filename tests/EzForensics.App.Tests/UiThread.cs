using System.Windows.Threading;

namespace EzForensics.App.Tests;

internal static class UiThread
{
    /// <summary>A thread that shuts its dispatcher down when <paramref name="body"/> ends: a thread that just exits leaves WPF's
    /// windows behind, and a later message to one crashes the test host.</summary>
    public static Thread Create(Action body) => new(() =>
    {
        try { body(); }
        finally { Dispatcher.FromThread(Thread.CurrentThread)?.InvokeShutdown(); }
    });
}
