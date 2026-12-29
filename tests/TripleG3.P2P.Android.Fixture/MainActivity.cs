using Android.App;
using Android.OS;
using Android.Content.PM;
using Android.Widget;
using Android.Util;
using Color = Android.Graphics.Color;
using Android.Views;

namespace TripleG3.P2P.AndroidFixture;

[Activity(Name = "com.tripleg3.p2p.synthetic.MainActivity", Label = "P2P Synthetic Fixture", MainLauncher = true, Exported = true)]
public sealed class MainActivity : Activity
{
    private const string LocalNetworkPermission = "android.permission.ACCESS_LOCAL_NETWORK";
    private const int PermissionRequest = 191;
    private TextView? label;
    private ProgressBar? spinner;
    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        var root = new FrameLayout(this);
        var background = new ImageView(this);
        background.SetImageResource(global::TripleG3.P2P.Android.Fixture.Resource.Drawable.alice_background);
        background.SetScaleType(ImageView.ScaleType.CenterCrop);
        root.AddView(background, new FrameLayout.LayoutParams(-1, -1));
        var panel = new LinearLayout(this) { Orientation = Orientation.Vertical };
        panel.SetGravity(GravityFlags.Center);
        panel.SetPadding(32, 28, 32, 28);
        panel.SetBackgroundColor(Color.Rgb(17, 24, 39));
        label = new TextView(this) { TextSize = 20, Gravity = GravityFlags.Center,
            Text = "Preparing synthetic P2P test…" };
        label.SetTextColor(Color.White);
        label.ContentDescription = "Synthetic P2P test status";
        spinner = new ProgressBar(this) { Indeterminate = true, ContentDescription = "Test in progress" };
        panel.AddView(label);
        panel.AddView(spinner);
        var panelLayout = new FrameLayout.LayoutParams(-1, -2, GravityFlags.Bottom) { LeftMargin = 24, RightMargin = 24, BottomMargin = 48 };
        root.AddView(panel, panelLayout);
        SetContentView(root);
        if (OperatingSystem.IsAndroidVersionAtLeast(37) && CheckSelfPermission(LocalNetworkPermission) != Permission.Granted)
        {
            SetStatus("Waiting for local network permission…", false);
            RequestPermissions([LocalNetworkPermission], PermissionRequest);
        }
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
            SetStatus("Local network permission denied; test not started.", false);
            File.WriteAllText(Path.Combine(FilesDir!.AbsolutePath, "result.txt"), "DENIED-LOCAL-NETWORK");
        }
    }

    private async Task RunAsync()
    {
        try
        {
            SetStatus("Running synthetic P2P test…", true);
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
            RunOnUiThread(() => SetStatus(host is null ? "Synthetic P2P test passed" : "Synthetic peer test passed", false));
        }
        catch (Exception error)
        {
            await File.WriteAllTextAsync(Path.Combine(FilesDir!.AbsolutePath, "result.txt"), "FAIL " + error.GetType().Name);
            Log.Error("P2PSynthetic", $"RESULT FAIL {error.GetType().Name}: {error.Message}");
            RunOnUiThread(() => SetStatus("Synthetic P2P test failed", false));
        }
    }

    private void SetStatus(string message, bool working)
    {
        if (label is not null) label.Text = message;
        if (spinner is not null) spinner.Visibility = working ? ViewStates.Visible : ViewStates.Gone;
    }
}
