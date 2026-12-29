using Android.App;
using Android.OS;
using Android.Widget;
using Android.Util;

namespace TripleG3.P2P.AndroidFixture;

[Activity(Name = "com.tripleg3.p2p.synthetic.MainActivity", Label = "P2P Synthetic Fixture", MainLauncher = true, Exported = true)]
public sealed class MainActivity : Activity
{
    private TextView? label;
    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        label = new TextView(this) { Text = "Synthetic P2P test running. No accounts or personal data." };
        SetContentView(label);
        _ = RunAsync();
    }

    private async Task RunAsync()
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            string resultPath = Path.Combine(FilesDir!.AbsolutePath, "result.txt");
            await File.WriteAllTextAsync(resultPath, "RUNNING-2");
            string? host = Intent?.GetStringExtra("host");
            if (host is null) await Fixture.RunAsync(FilesDir!.AbsolutePath, deadline.Token);
            else if (host == "listen") await Fixture.RunRemoteServerAsync(FilesDir!.AbsolutePath, deadline.Token);
            else
            {
                string? port = Intent?.GetStringExtra("port");
                string? pin = Intent?.GetStringExtra("pin");
                if (!int.TryParse(port, out int parsed) || pin is null) throw new InvalidOperationException("Invalid synthetic peer configuration.");
                await Fixture.RunRemoteAsync(host, parsed, pin, deadline.Token);
            }
            await File.WriteAllTextAsync(resultPath, host is null ? "PASS-2" : "PASS-PEER");
            Log.Info("P2PSynthetic", "RESULT PASS-2");
            RunOnUiThread(() => { if (label is not null) label.Text = "Synthetic P2P test PASS-2"; });
        }
        catch (Exception error)
        {
            await File.WriteAllTextAsync(Path.Combine(FilesDir!.AbsolutePath, "result.txt"), "FAIL " + error.GetType().Name);
            Log.Error("P2PSynthetic", $"RESULT FAIL {error.GetType().Name}: {error.Message}");
            RunOnUiThread(() => { if (label is not null) label.Text = "Synthetic P2P test FAILED"; });
        }
    }
}
