using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;

namespace AMPIPTV;

[Activity(
    ResizeableActivity = true,
    Theme = "@style/Maui.SplashTheme",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    ScreenOrientation = ScreenOrientation.Landscape,
    ConfigurationChanges = ConfigChanges.ScreenSize |
                           ConfigChanges.Orientation |
                           ConfigChanges.UiMode |
                           ConfigChanges.ScreenLayout |
                           ConfigChanges.SmallestScreenSize |
                           ConfigChanges.Density)]

[IntentFilter(
    new[] { Android.Content.Intent.ActionMain },
    Categories = new[] {
        Android.Content.Intent.CategoryLeanbackLauncher
    })]

public class MainActivity : MauiAppCompatActivity
{
    public static bool IsAndroidTV { get; private set; }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        IsAndroidTV =
            PackageManager?.HasSystemFeature(
                Android.Content.PM.PackageManager.FeatureLeanback
            ) == true;

        RequestedOrientation = ScreenOrientation.Landscape;
    }

    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e?.Action == KeyEventActions.Down)
        {
            string? remoteKey = e.KeyCode switch
            {
                Keycode.DpadUp => "Up",
                Keycode.DpadDown => "Down",
                Keycode.DpadLeft => "Left",
                Keycode.DpadRight => "Right",
                Keycode.DpadCenter => "Select",
                Keycode.Enter => "Select",
                Keycode.Back => "Back",
                Keycode.Escape => "Back",
                _ => null
            };

            if (remoteKey != null &&
                MainPage.ActiveInstance?.HandleAndroidRemoteKey(remoteKey) == true)
            {
                return true;
            }
        }

        return base.DispatchKeyEvent(e);
    }
}