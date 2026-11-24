using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MovieLibrary;

public sealed class MainForm : Form
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly string _url;
    private readonly string _dataDir;

    public MainForm(string url, string dataDir)
    {
        _url = url;
        _dataDir = dataDir;
        Text = "观影资料库";
        var wa = Screen.PrimaryScreen.WorkingArea;
        Width = (int)(wa.Width * 0.8);
        Height = (int)(wa.Height * 0.82);
        MinimumSize = new Size(960, 620);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(242, 243, 246);
        Controls.Add(_web);
        Load += OnLoad;
    }

    private async void OnLoad(object? sender, EventArgs e)
    {
        var env = await CoreWebView2Environment.CreateAsync(
            userDataFolder: Path.Combine(_dataDir, "webview2"));
        await _web.EnsureCoreWebView2Async(env);
        var settings = _web.CoreWebView2.Settings;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        _web.CoreWebView2.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) &&
                (uri.Scheme == "http" || uri.Scheme == "https"))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
            }
        };
        _web.Source = new Uri(_url);
    }
}