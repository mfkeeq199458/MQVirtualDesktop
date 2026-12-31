namespace MQVirtualDesktop;

// Subscribe before the host exists; minimization does not end the subscription.
internal static class WindowPresence
{
    internal static void Track(System.Windows.Window window, string? expected = null)
    {
        var stop = new CancellationTokenSource();
        window.Closed += (_, _) => stop.Cancel();
        window.Loaded += Started;
        async void Started(object sender, System.Windows.RoutedEventArgs e)
        {
            window.Loaded -= Started;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var lease = await LifetimePipe.Open(expected, stop.Token);
                    await lease.Send("window");
                    if (await lease.WaitForExit(stop.Token) && !stop.IsCancellationRequested)
                    {
                        window.Close();
                        return;
                    }
                }
                catch (Exception) when (!stop.IsCancellationRequested) { await Task.Delay(500); }
                catch (Exception) when (stop.IsCancellationRequested) { return; }
            }
        }
    }
}
