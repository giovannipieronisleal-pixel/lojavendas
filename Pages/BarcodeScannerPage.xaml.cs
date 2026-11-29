using BarcodeScanning;

namespace lojavendas.Pages;

public partial class BarcodeScannerPage : ContentPage
{
    private readonly TaskCompletionSource<string?> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _hasCompleted;
    private bool _torchOn;

    public BarcodeScannerPage(string? title = null, string? subtitle = null)
    {
        InitializeComponent();

        if (!string.IsNullOrWhiteSpace(title))
            TitleLabel.Text = title;
        if (!string.IsNullOrWhiteSpace(subtitle))
            SubtitleLabel.Text = subtitle;

        BarcodeCameraView.BarcodeSymbologies =
            BarcodeFormats.Ean13 |
            BarcodeFormats.Ean8 |
            BarcodeFormats.Upca |
            BarcodeFormats.Upce |
            BarcodeFormats.Code128 |
            BarcodeFormats.Code39 |
            BarcodeFormats.Code93 |
            BarcodeFormats.I2OF5 |
            BarcodeFormats.CodaBar |
            BarcodeFormats.GS1DataBar |
            BarcodeFormats.QRCode;
    }

    public Task<string?> Completion => _completion.Task;

    /// <summary>
    /// Solicita permissão de câmera com segurança (preservando a sessão ativa) e abre o leitor modal.
    /// </summary>
    public static async Task<string?> ScanAsync(Page hostPage, string? title = null, string? subtitle = null)
    {
        var shell = Shell.Current as AppShell;
        bool permissionGranted;
        try
        {
            if (shell is not null)
                shell.SuppressAutoSignOut = true;

            permissionGranted = await Methods.AskForRequiredPermissionAsync();
        }
        catch (Exception)
        {
            permissionGranted = false;
        }
        finally
        {
            if (shell is not null)
                shell.SuppressAutoSignOut = false;
        }

        if (!permissionGranted)
        {
            await hostPage.DisplayAlertAsync(
                "Câmera não liberada",
                "Permita o acesso à câmera nas configurações do aparelho para ler códigos de barras.",
                "OK");
            return null;
        }

        var scannerPage = new BarcodeScannerPage(title, subtitle);
        await hostPage.Navigation.PushModalAsync(scannerPage);
        return await scannerPage.Completion;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        if (Volatile.Read(ref _hasCompleted) == 0)
        {
            BarcodeCameraView.PauseScanning = false;
            BarcodeCameraView.CameraEnabled = true;
        }
    }

    protected override void OnDisappearing()
    {
        BarcodeCameraView.TorchOn = false;
        BarcodeCameraView.CameraEnabled = false;
        _completion.TrySetResult(null);
        base.OnDisappearing();
    }

    private void OnDetectionFinished(object? sender, OnDetectionFinishedEventArg e)
    {
        if (e.BarcodeResults is null || e.BarcodeResults.Count == 0)
            return;

        string? detectedCode = null;
        foreach (var item in e.BarcodeResults)
        {
            var candidate = !string.IsNullOrWhiteSpace(item.DisplayValue)
                ? item.DisplayValue.Trim()
                : item.RawValue?.Trim();

            if (!string.IsNullOrWhiteSpace(candidate))
            {
                detectedCode = candidate;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(detectedCode))
            return;

        if (Interlocked.CompareExchange(ref _hasCompleted, 1, 0) != 0)
            return;

        var finalCode = detectedCode;
        Dispatcher.Dispatch(async () =>
        {
            BarcodeCameraView.PauseScanning = true;
            BarcodeCameraView.TorchOn = false;
            BarcodeCameraView.CameraEnabled = false;
            _completion.TrySetResult(finalCode);

            if (Navigation.ModalStack.Contains(this))
                await Navigation.PopModalAsync();
        });
    }

    private void OnToggleTorchClicked(object? sender, EventArgs e)
    {
        _torchOn = !_torchOn;
        BarcodeCameraView.TorchOn = _torchOn;
        TorchButton.BackgroundColor = _torchOn ? Color.FromArgb("#D4E6B0") : Color.FromArgb("#293F35");
        TorchButton.TextColor = _torchOn ? Color.FromArgb("#1D2B24") : Colors.White;
        TorchButton.Text = _torchOn ? "☀  Lanterna ligada" : "☀  Lanterna";
    }

    private async void OnManualEntryClicked(object? sender, EventArgs e)
    {
        BarcodeCameraView.PauseScanning = true;
        var typed = await DisplayPromptAsync(
            "Digitar código de barras",
            "Informe os números do código de barras manualmente:",
            "Confirmar",
            "Voltar",
            "Ex.: 7894900011517",
            maxLength: 64,
            keyboard: Keyboard.Text);

        if (string.IsNullOrWhiteSpace(typed))
        {
            if (Volatile.Read(ref _hasCompleted) == 0)
                BarcodeCameraView.PauseScanning = false;
            return;
        }

        if (Interlocked.CompareExchange(ref _hasCompleted, 1, 0) != 0)
            return;

        BarcodeCameraView.TorchOn = false;
        BarcodeCameraView.CameraEnabled = false;
        _completion.TrySetResult(typed.Trim());

        if (Navigation.ModalStack.Contains(this))
            await Navigation.PopModalAsync();
    }

    private async void OnCancelClicked(object? sender, EventArgs e)
    {
        if (Interlocked.CompareExchange(ref _hasCompleted, 1, 0) == 0)
            _completion.TrySetResult(null);

        BarcodeCameraView.TorchOn = false;
        BarcodeCameraView.CameraEnabled = false;

        if (Navigation.ModalStack.Contains(this))
            await Navigation.PopModalAsync();
    }
}
