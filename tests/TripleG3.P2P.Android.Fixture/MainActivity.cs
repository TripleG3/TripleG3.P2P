using Android.App;
using Android.OS;
using Android.Content.PM;
using Android.Widget;
using Android.Util;

namespace TripleG3.P2P.AndroidFixture;

[Activity(Name = "com.tripleg3.p2p.synthetic.MainActivity", Label = "P2P Synthetic Fixture", MainLauncher = true, Exported = true)]
public sealed class MainActivity : Activity
{
    private const string LocalNetworkPermission = "android.permission.ACCESS_LOCAL_NETWORK";
    private const int PermissionRequest = 191;
    private TextView? label;
    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        label = new TextView(this) { Text = "Synthetic P2P test. Local network access is needed for the approved peer check." };
        SetContentView(label);
        if (OperatingSystem.IsAndroidVersionAtLeast(37) && CheckSelfPermission(LocalNetworkPermission) != Permission.Granted)
            RequestPermissions([LocalNetworkPermission], PermissionRequest);
        else
            _ = RunAsync();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != PermissionRequest) return;
        if (grantResults.Length == 1 && grantResults[0] == Permission.Granted) _ = RunAsync();
        else
        {
            if (label is not null) label.Text = "Local network permission denied; test not started.";
            File.WriteAllText(Path.Combine(FilesDir!.AbsolutePath, "result.txt"), "DENIED-LOCAL-NETWORK");
        }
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
