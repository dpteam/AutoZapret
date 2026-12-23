using Android.Content;
using Android.Content.PM;
using Android.Content.Res;

namespace AutoZapret.Android
{
    internal static class TvMode
    {
        // Размер экрана здесь не помогает: у планшета те же разрешения, что у ТВ.
        internal static bool IsTelevision(Context context) =>
            (context.Resources.Configuration.UiMode & UiMode.TypeMask) == UiMode.TypeTelevision ||
            context.PackageManager.HasSystemFeature(PackageManager.FeatureLeanback);
    }

    public sealed partial class MainActivity
    {
        private bool _television;

        // На Android 13+ системный «Назад» может прийти без KeyEvent.
        // Типы API 33 держим в отдельном классе для старых прошивок.
        [System.Runtime.Versioning.SupportedOSPlatform("android33.0")]
        private sealed class TvBack : Java.Lang.Object, global::Android.Window.IOnBackInvokedCallback
        {
            private readonly MainActivity _activity;

            internal TvBack(MainActivity activity) { _activity = activity; }

            public void OnBackInvoked() => _activity.BackOnTv();

            internal void Remove() => _activity.OnBackInvokedDispatcher.UnregisterOnBackInvokedCallback(this);
        }

        private System.Action _removeTvBack;

        private void PrepareTv()
        {
            _web.Focusable = true;
            _web.FocusableInTouchMode = true;
            _web.RequestFocus();

            if (System.OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                var callback = new TvBack(this);
                OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(
                    global::Android.Window.IOnBackInvokedDispatcher.PriorityDefault, callback);
                _removeTvBack = callback.Remove;
            }
        }

        public override bool OnKeyUp(global::Android.Views.Keycode keyCode, global::Android.Views.KeyEvent e)
        {
            if (!_television || keyCode != global::Android.Views.Keycode.Back)
                return base.OnKeyUp(keyCode, e);
            if (!e.IsCanceled) BackOnTv();
            return true;
        }

        private void BackOnTv()
        {
            // Выход с главной страницы оставляет уже запущенную службу в работе.
            _web.EvaluateJavascript("if (!window.azTvBack || !window.azTvBack()) Android.post('{\"action\":\"tv.exit\"}');", null);
        }
    }
}
