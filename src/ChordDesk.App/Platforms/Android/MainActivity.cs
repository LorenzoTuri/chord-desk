using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace ChordDesk.App;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        Platforms.Android.AndroidTransferPicker.Complete(requestCode, resultCode, data);
        Platforms.Android.AndroidLibraryFolderPicker.Complete(requestCode, resultCode, data);
        Platforms.Android.AndroidGoogleDriveAccessTokenSource.Complete(requestCode, resultCode, data);
    }
}
