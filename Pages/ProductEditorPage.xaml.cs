using System.Globalization;
using lojavendas.Models;
using lojavendas.Services;

namespace lojavendas.Pages;

public partial class ProductEditorPage : ContentPage
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    private readonly BarcodeProductLookupService _lookupService;
    private readonly IReadOnlyList<ProductRecord> _existingProducts;
    private readonly TaskCompletionSource<ProductInput?> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _isEditing;
    private readonly int? _editingProductId;
    private readonly string? _initialBarcode;
    private bool _initialLookupTriggered;
    private bool _suppressAutoCloseResult;
    private CancellationTokenSource? _lookupCts;
    private string _saleUnit = ProductUnits.Unit;

    public ProductEditorPage()
        : this(new BarcodeProductLookupService(), [], null)
    {
    }

    public ProductEditorPage(
        BarcodeProductLookupService lookupService,
        IReadOnlyList<ProductRecord>? existingProducts = null,
        string? initialBarcode = null)
    {
        InitializeComponent();
        _lookupService = lookupService;
        _existingProducts = existingProducts ?? [];
        _initialBarcode = string.IsNullOrWhiteSpace(initialBarcode) ? null : initialBarcode.Trim();
        SetSaleUnit(ProductUnits.Unit);

        if (_initialBarcode is not null)
            CodeEntry.Text = _initialBarcode;
    }

    /// <summary>
    /// Abre o editor preenchido com os dados de um produto existente.
    /// </summary>
    public ProductEditorPage(
        ProductRecord product,
        BarcodeProductLookupService? lookupService = null,
        IReadOnlyList<ProductRecord>? existingProducts = null)
        : this(lookupService ?? new BarcodeProductLookupService(), existingProducts, null)
    {
        _isEditing = true;
        _editingProductId = product.Id;
        TitleLabel.Text = "Editar produto";
        SubtitleLabel.Text = "Altere as informações, escaneie um novo código ou corrija o estoque.";
        NameEntry.Text = product.Name;
        CodeEntry.Text = product.Code;
        CategoryEntry.Text = product.Category;
        PriceEntry.Text = product.Price.ToString("0.00", PtBr);
        SetSaleUnit(product.SaleUnit);
        StockEntry.Text = ProductUnits.FormatNumber(product.StockQuantity, product.IsSoldByWeight);
    }

    public Task<ProductInput?> Completion => _completion.Task;

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (!_initialLookupTriggered && _initialBarcode is not null)
        {
            _initialLookupTriggered = true;
            await LookupAndApplyBarcodeAsync(_initialBarcode, overwriteExistingFields: true);
        }
    }

    protected override void OnDisappearing()
    {
        if (!_suppressAutoCloseResult)
        {
            _lookupCts?.Cancel();
            _completion.TrySetResult(null);
        }
        base.OnDisappearing();
    }

    private async void OnScanBarcodeClicked(object? sender, EventArgs e)
    {
        ErrorLabel.IsVisible = false;
        _suppressAutoCloseResult = true;
        string? scannedCode;
        try
        {
            scannedCode = await BarcodeScannerPage.ScanAsync(
                this,
                "Ler código do produto",
                "Aponte a câmera para o código de barras para preencher o nome.");
        }
        finally
        {
            _suppressAutoCloseResult = false;
        }

        if (string.IsNullOrWhiteSpace(scannedCode))
            return;

        CodeEntry.Text = scannedCode.Trim();
        await LookupAndApplyBarcodeAsync(scannedCode.Trim(), overwriteExistingFields: !_isEditing);
    }

    private async void OnLookupCodeClicked(object? sender, EventArgs e)
    {
        ErrorLabel.IsVisible = false;
        var code = CodeEntry.Text?.Trim();
        if (string.IsNullOrWhiteSpace(code))
        {
            ShowBarcodeStatus("Digite ou leia um código de barras antes de buscar o nome.", isWarning: true);
            return;
        }

        await LookupAndApplyBarcodeAsync(code, overwriteExistingFields: true);
    }

    private async Task LookupAndApplyBarcodeAsync(string code, bool overwriteExistingFields)
    {
        var duplicate = _existingProducts.FirstOrDefault(p =>
            p.Id != _editingProductId &&
            string.Equals(p.Code.Trim(), code, StringComparison.OrdinalIgnoreCase));

        if (duplicate is not null)
        {
            ShowBarcodeStatus(
                $"Atenção: este código já está cadastrado como “{duplicate.Name}” ({duplicate.PriceText}).",
                isWarning: true);
            return;
        }

        _lookupCts?.Cancel();
        _lookupCts?.Dispose();
        var cts = new CancellationTokenSource();
        _lookupCts = cts;

        LookupBarcodeButton.IsEnabled = false;
        ShowBarcodeStatus("Consultando produto pelo código de barras...", isMuted: true);

        try
        {
            var suggestion = await _lookupService.LookupAsync(code, cts.Token);
            if (cts.IsCancellationRequested)
                return;

            if (suggestion is null)
            {
                ShowBarcodeStatus(
                    "Código lido! Produto não encontrado na base online — informe o nome manualmente.",
                    isMuted: true);
                if (string.IsNullOrWhiteSpace(NameEntry.Text))
                    NameEntry.Focus();
                return;
            }

            if (suggestion.SuggestedSaleUnit == ProductUnits.Kilogram && !_isEditing)
                SetSaleUnit(ProductUnits.Kilogram);

            if (!string.IsNullOrWhiteSpace(suggestion.Name) &&
                (overwriteExistingFields || string.IsNullOrWhiteSpace(NameEntry.Text)))
            {
                NameEntry.Text = suggestion.Name;
            }

            if (!string.IsNullOrWhiteSpace(suggestion.Category) &&
                (overwriteExistingFields || string.IsNullOrWhiteSpace(CategoryEntry.Text)))
            {
                CategoryEntry.Text = suggestion.Category;
            }

            if (string.IsNullOrWhiteSpace(suggestion.Name))
            {
                ShowBarcodeStatus(
                    "Etiqueta de balança identificada (venda por quilo). Informe o código PLU e o nome do frio/produto.",
                    isMuted: true);
                NameEntry.Focus();
            }
            else
            {
                ShowBarcodeStatus($"✓ Nome preenchido automaticamente: {suggestion.Name}", isSuccess: true);
                if (string.IsNullOrWhiteSpace(PriceEntry.Text))
                    PriceEntry.Focus();
            }
        }
        catch (OperationCanceledException)
        {
            // Nova consulta iniciada ou tela fechada.
        }
        catch (Exception)
        {
            ShowBarcodeStatus(
                "Sem conexão para buscar o nome agora. O código já foi preenchido.",
                isMuted: true);
        }
        finally
        {
            if (ReferenceEquals(_lookupCts, cts))
                LookupBarcodeButton.IsEnabled = true;
        }
    }

    private void ShowBarcodeStatus(string message, bool isSuccess = false, bool isWarning = false, bool isMuted = false)
    {
        BarcodeStatusLabel.Text = message;
        BarcodeStatusLabel.TextColor = isWarning
            ? Color.FromArgb("#B84F42")
            : isSuccess
                ? Color.FromArgb("#416349")
                : isMuted
                    ? Color.FromArgb("#727871")
                    : Color.FromArgb("#242B28");
        BarcodeStatusLabel.IsVisible = true;
    }

    private void OnUnitModeClicked(object? sender, EventArgs e) =>
        SetSaleUnit(ProductUnits.Unit);

    private void OnKilogramModeClicked(object? sender, EventArgs e) =>
        SetSaleUnit(ProductUnits.Kilogram);

    private async void OnPickCategoryClicked(object? sender, EventArgs e)
    {
        var categories = ProductCategories.BuildAvailableCategories(_existingProducts).ToArray();
        var selected = await DisplayActionSheetAsync(
            "Escolha a categoria do produto",
            "Cancelar",
            null,
            categories);

        if (!string.IsNullOrWhiteSpace(selected) && selected != "Cancelar")
            CategoryEntry.Text = selected;
    }

    private void SetSaleUnit(string saleUnit)
    {
        _saleUnit = ProductUnits.Normalize(saleUnit);
        var isKg = ProductUnits.IsKilogram(_saleUnit);

        SetModeButtonStyle(UnitModeButton, !isKg);
        SetModeButtonStyle(KilogramModeButton, isKg);

        PriceLabel.Text = isKg ? "Preço por quilo (R$/kg)" : "Preço de venda (R$)";
        StockLabel.Text = _isEditing
            ? (isKg ? "Estoque atual (kg)" : "Estoque atual (un.)")
            : (isKg ? "Estoque inicial (kg)" : "Estoque inicial (un.)");
        StockEntry.Placeholder = isKg ? "Ex.: 2,500" : "0";
    }

    private static void SetModeButtonStyle(Button button, bool isSelected)
    {
        button.BackgroundColor = isSelected ? Color.FromArgb("#EBEFE6") : Colors.White;
        button.TextColor = isSelected ? Color.FromArgb("#293F35") : Color.FromArgb("#242B28");
        button.BorderColor = isSelected ? Color.FromArgb("#52675E") : Color.FromArgb("#D7DBD2");
    }

    private async void OnSaveClicked(object? sender, EventArgs e)
    {
        ErrorLabel.IsVisible = false;
        if (!MoneyParser.TryParse(PriceEntry.Text, out var price) || price <= 0)
        {
            ErrorLabel.Text = "Informe um preço válido maior que zero.";
            ErrorLabel.IsVisible = true;
            return;
        }

        var isKg = ProductUnits.IsKilogram(_saleUnit);
        decimal stock;
        if (isKg)
        {
            if (!MoneyParser.TryParse(StockEntry.Text, out stock) || stock < 0)
            {
                ErrorLabel.Text = "Informe uma quantidade em quilos válida (ex.: 2,5 ou 0,500).";
                ErrorLabel.IsVisible = true;
                return;
            }
            stock = decimal.Round(stock, 3, MidpointRounding.AwayFromZero);
        }
        else
        {
            if (!int.TryParse(StockEntry.Text?.Trim(), out var intStock) || intStock < 0)
            {
                ErrorLabel.Text = "Informe um número inteiro válido para o estoque em unidades.";
                ErrorLabel.IsVisible = true;
                return;
            }
            stock = intStock;
        }

        if (string.IsNullOrWhiteSpace(NameEntry.Text) ||
            string.IsNullOrWhiteSpace(CodeEntry.Text) ||
            string.IsNullOrWhiteSpace(CategoryEntry.Text))
        {
            ErrorLabel.Text = "Preencha nome, código e categoria.";
            ErrorLabel.IsVisible = true;
            return;
        }

        _lookupCts?.Cancel();
        _completion.TrySetResult(new ProductInput
        {
            Name = NameEntry.Text.Trim(),
            Code = CodeEntry.Text.Trim(),
            Category = CategoryEntry.Text.Trim(),
            SaleUnit = _saleUnit,
            Price = price,
            Stock = stock
        });
        await Navigation.PopModalAsync();
    }

    private async void OnCancelClicked(object? sender, EventArgs e)
    {
        _lookupCts?.Cancel();
        _completion.TrySetResult(null);
        await Navigation.PopModalAsync();
    }
}
