using System.Globalization;
using QRCoder;

namespace Shamash.Pc;

/// <summary>
/// "Pair phone": asks the home server for a one-time code and shows it as a QR code plus text.
/// Closing hides it (the tray keeps one instance); the code is requested again on every show.
/// </summary>
internal sealed class PairForm : Form
{
    private readonly HomeLinkService _home;
    private readonly PictureBox _qr = new() { Size = new Size(320, 320), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.White };
    private readonly Label _code = new() { AutoSize = false, Height = 50, Width = 320, TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Consolas", 28f, FontStyle.Bold) };
    private readonly Label _note = new() { AutoSize = false, Height = 60, Width = 320, TextAlign = ContentAlignment.MiddleCenter };
    private readonly Button _again = new() { Text = "New code", AutoSize = true };
    private int _generation;

    public PairForm(HomeLinkService home)
    {
        _home = home;
        Text = "Pair phone";
        RightToLeft = RightToLeft.No;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        _again.Anchor = AnchorStyles.None;
        _again.Click += async (_, _) => await RequestAsync();
        panel.Controls.AddRange([_qr, _code, _note, _again]);
        Controls.Add(panel);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) _ = RequestAsync();
    }

    private async Task RequestAsync()
    {
        var mine = ++_generation;
        _again.Enabled = false;
        _qr.Image = null;
        _code.Text = "";
        _note.Text = "Asking the home server for a code…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var offer = await _home.RequestPairingAsync(cts.Token);
            if (mine != _generation) return;
            _qr.Image = RenderQr(PairingPayload.Build(offer.HomeUrl, offer.ClientId, offer.Code.Code));
            _code.Text = offer.Code.Code;
            _note.Text = $"Scan with the Shamash phone app, or type the code.\nValid until {offer.Code.ExpiresAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)} (10 minutes, one use).";
        }
        catch (Exception ex)
        {
            if (mine != _generation) return;
            _note.Text = ex is InvalidOperationException ? ex.Message : "Could not get a code: " + ex.Message;
        }
        finally
        {
            if (mine == _generation) _again.Enabled = true;
        }
    }

    private static Bitmap RenderQr(string payload)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        var modules = data.ModuleMatrix.Count;
        var png = new PngByteQRCode(data).GetGraphic(Math.Max(1, 320 / modules));
        using var ms = new MemoryStream(png);
        using var tmp = new Bitmap(ms);
        return new Bitmap(tmp);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            _generation++;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }
}
