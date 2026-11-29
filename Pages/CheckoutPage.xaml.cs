using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using lojavendas.Models;
using lojavendas.Services;
using Microsoft.Extensions.Logging;

namespace lojavendas.Pages;

public sealed class CartLine : INotifyPropertyChanged
{
    public ProductRecord Product { get; }
    public decimal Quantity { get; private set; }
    public decimal Subtotal => decimal.Round(Product.Price * Quantity, 2, MidpointRounding.AwayFromZero);
    public string SubtotalText => Subtotal.ToString("C", CultureInfo.GetCultureInfo("pt-BR"));
    public string QuantityText => Product.IsSoldByWeight
        ? ProductUnits.FormatQuantity(Quantity, isKilogram: true)
        : $"{Quantity:0}x";

    public CartLine(ProductRecord product, decimal quantity)
    {
        Product = product;
        Quantity = quantity;
    }

    public void AddQuantity(decimal quantity)
    {
        Quantity += quantity;
        OnPropertyChanged(nameof(Quantity));
        OnPropertyChanged(nameof(QuantityText));
        OnPropertyChanged(nameof(Subtotal));
        OnPropertyChanged(nameof(SubtotalText));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public partial class CheckoutPage : ContentPage
{
    private readonly CommerceService _commerceService;
    private readonly ILocalAuthenticationService _authenticationService;
    private readonly BarcodeProductLookupService _lookupService;
    private readonly ILogger<CheckoutPage> _logger;
    private readonly ObservableCollection<CartLine> _cart = [];
    private readonly ObservableCollection<ProductRecord> _searchResults = [];
    private readonly List<ProductRecord> _availableProducts = [];
    private ProductRecord? _selectedProduct;
    private decimal _quantity = 1m;
    private string _paymentMethod = "Dinheiro";
    private bool _isUpdatingSearchText;
    private bool _isUpdatingQuantityText;
    private string? _lastOperatorUsername;
    private int _loadedProductsVersion = -1;

    public CheckoutPage(
        CommerceService commerceService,
        ILocalAuthenticationService authenticationService,
        BarcodeProductLookupService lookupService,
        ILogger<CheckoutPage> logger)
    {
        InitializeComponent();
        _commerceService = commerceService;
        _authenticationService = authenticationService;
        _lookupService = lookupService;
        _logger = logger;
        Cart = _cart;
        SearchResults = _searchResults;
        BindingContext = this;

        SetPaymentMethod("Dinheiro");
        _cart.CollectionChanged += (_, _) => UpdateTotals();
    }

    public ObservableCollection<CartLine> Cart { get; }
    public ObservableCollection<ProductRecord> SearchResults { get; }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        var employee = _authenticationService.CurrentEmployee;
        if (employee is null || !employee.IsActive)
        {
            await Shell.Current.GoToAsync(AppRoutes.Login, false);
            return;
        }

        if (!string.Equals(_lastOperatorUsername, employee.Username, StringComparison.OrdinalIgnoreCase))
        {
            _cart.Clear();
            AmountReceivedEntry.Text = string.Empty;
            SetPaymentMethod("Dinheiro");
            _lastOperatorUsername = employee.Username;
        }

        var isSeller = employee.Role == EmployeeRoles.Seller;
        BackToSalesButton.IsVisible = !isSeller;
        DebtorsTabButton.IsVisible = !isSeller;
        SellerLabel.Text = employee.Name;

        if (_loadedProductsVersion == _commerceService.DataVersion)
            return;

        await Task.Yield();
        try
        {
            await RefreshProductsAsync();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Falha ao carregar produtos disponíveis para o caixa.");
            await DisplayAlertAsync("Erro ao carregar produtos", "Não foi possível consultar o catálogo local.", "OK");
        }
    }

    private decimal Total => _cart.Sum(line => line.Subtotal);
    private string FormatCurrency(decimal value) =>
        value.ToString("C", System.Globalization.CultureInfo.GetCultureInfo("pt-BR"));

    private async void OnBackToSalesClicked(object? sender, EventArgs e) =>
        await Shell.Current.GoToAsync(AppRoutes.Sales, false);

    private async void OnDebtorsClicked(object? sender, EventArgs e) =>
        await Shell.Current.GoToAsync(AppRoutes.Debtors, false);

    private void OnProductSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_isUpdatingSearchText)
            return;

        ScanFeedbackLabel.IsVisible = false;
        _selectedProduct = null;
        SetQuantityValue(1m, isKilogram: false);
        QuantityTitleLabel.Text = "Quantidade";
        FilterProducts(e.NewTextValue);
    }

    private void OnProductSearchCompleted(object? sender, EventArgs e) =>
        SelectSearchResult();

    private void OnProductSearchClicked(object? sender, EventArgs e) =>
        SelectSearchResult();

    private async void OnScanBarcodeClicked(object? sender, EventArgs e)
    {
        CheckoutErrorLabel.IsVisible = false;
        ScanFeedbackLabel.IsVisible = false;

        var scannedCode = await BarcodeScannerPage.ScanAsync(
            this,
            "Passar produto no caixa",
            "Aponte a câmera para o código de barras para adicionar à venda.");

        if (string.IsNullOrWhiteSpace(scannedCode))
            return;

        await HandleScannedBarcodeAsync(scannedCode.Trim());
    }

    private async Task HandleScannedBarcodeAsync(string code)
    {
        CheckoutErrorLabel.IsVisible = false;
        ScanFeedbackLabel.IsVisible = false;

        if (_loadedProductsVersion != _commerceService.DataVersion)
            await RefreshProductsAsync();

        var product = _availableProducts.FirstOrDefault(p =>
                          string.Equals(p.Code.Trim(), code, StringComparison.OrdinalIgnoreCase)) ??
                      BarcodeProductLookupService.TryMatchScaleBarcodeProduct(code, _availableProducts);

        if (product is not null)
        {
            if (product.IsSoldByWeight)
            {
                SelectProduct(product);
                ShowScanFeedback($"✓ {product.Name} identificado! Informe o peso (kg) e toque em Adicionar.");
                QuantityEntry.Focus();
                return;
            }

            var unitsToAdd = _selectedProduct is null &&
                             int.TryParse(QuantityEntry.Text?.Trim(), out var parsedUnits) &&
                             parsedUnits > 0
                ? parsedUnits
                : 1;

            var currentInCart = _cart.FirstOrDefault(line => line.Product.Id == product.Id)?.Quantity ?? 0m;
            if (currentInCart + unitsToAdd > product.StockQuantity)
            {
                ShowCheckoutError($"Estoque disponível de {product.Name}: {product.StockText}.");
                return;
            }

            var existingLine = _cart.FirstOrDefault(item => item.Product.Id == product.Id);
            if (existingLine is null)
                _cart.Add(new CartLine(product, unitsToAdd));
            else
                existingLine.AddQuantity(unitsToAdd);

            _selectedProduct = null;
            QuantityTitleLabel.Text = "Quantidade";
            SetQuantityValue(1m, isKilogram: false);
            _isUpdatingSearchText = true;
            ProductSearchEntry.Text = string.Empty;
            _isUpdatingSearchText = false;
            _searchResults.Clear();
            ProductSearchResults.IsVisible = false;
            NoProductsFoundLabel.IsVisible = false;
            UpdateTotals();
            DismissKeyboard();
            ShowScanFeedback($"✓ {product.Name} adicionado à venda ({unitsToAdd}x · {product.PriceText}).");
            return;
        }

        IReadOnlyList<ProductRecord> allProducts = [];
        try
        {
            allProducts = await _commerceService.GetProductsAsync(availableOnly: false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Falha ao consultar catálogo completo após leitura de código.");
        }

        var outOfStock = allProducts.FirstOrDefault(p =>
                             string.Equals(p.Code.Trim(), code, StringComparison.OrdinalIgnoreCase)) ??
                         BarcodeProductLookupService.TryMatchScaleBarcodeProduct(code, allProducts);

        if (outOfStock is not null)
        {
            ShowCheckoutError($"“{outOfStock.Name}” foi identificado, mas está sem estoque cadastrado.");
            return;
        }

        if (_authenticationService.CurrentEmployee?.Role == EmployeeRoles.Administration)
        {
            var registerNow = await DisplayAlertAsync(
                "Produto ainda não cadastrado",
                $"O código {code} ainda não está no catálogo da loja.\nDeseja cadastrá-lo agora (buscando o nome automaticamente) e já incluir na venda?",
                "Cadastrar agora",
                "Cancelar");

            if (registerNow)
            {
                var editor = new ProductEditorPage(_lookupService, allProducts, code);
                await Navigation.PushModalAsync(editor);
                var input = await editor.Completion;
                if (input is not null)
                {
                    try
                    {
                        await _commerceService.CreateProductAsync(input);
                        await RefreshProductsAsync();
                        if (input.Stock > 0)
                            await HandleScannedBarcodeAsync(input.Code);
                        else
                            ShowScanFeedback($"✓ “{input.Name}” cadastrado no catálogo (estoque 0).");
                    }
                    catch (Exception exception)
                    {
                        _logger.LogError(exception, "Falha ao cadastrar produto diretamente pelo caixa.");
                        ShowCheckoutError(exception.Message);
                    }
                }
            }
            return;
        }

        var suggestion = await _lookupService.LookupAsync(code);
        if (suggestion is not null && !string.IsNullOrWhiteSpace(suggestion.Name))
            ShowCheckoutError($"O produto “{suggestion.Name}” (código {code}) ainda não está cadastrado na loja.");
        else
            ShowCheckoutError($"Nenhum produto cadastrado com o código {code}.");
    }

    private void ShowScanFeedback(string message)
    {
        ScanFeedbackLabel.Text = message;
        ScanFeedbackLabel.IsVisible = true;
    }

    private void OnSearchResultTapped(object? sender, TappedEventArgs e)
    {
        if (sender is BindableObject { BindingContext: ProductRecord product })
            SelectProduct(product);
    }

    private void FilterProducts(string? query)
    {
        _searchResults.Clear();
        var normalizedQuery = query?.Trim();
        if (string.IsNullOrEmpty(normalizedQuery))
        {
            ProductSearchResults.IsVisible = false;
            NoProductsFoundLabel.IsVisible = false;
            return;
        }

        var matches = _availableProducts
            .Where(product =>
                product.Name.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase) ||
                product.Code.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase) ||
                product.CategoryDisplay.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(product => string.Equals(product.Code, normalizedQuery, StringComparison.OrdinalIgnoreCase))
            .ThenBy(product => product.Name)
            .Take(8)
            .ToList();

        if (matches.Count == 0 &&
            BarcodeProductLookupService.TryMatchScaleBarcodeProduct(normalizedQuery, _availableProducts) is { } scaleProduct)
        {
            matches.Add(scaleProduct);
        }

        foreach (var product in matches)
            _searchResults.Add(product);

        ProductSearchResults.IsVisible = matches.Count > 0;
        NoProductsFoundLabel.IsVisible = matches.Count == 0;
    }

    private void SelectSearchResult()
    {
        if (_searchResults.Count == 0)
            return;

        var query = ProductSearchEntry.Text?.Trim();
        var match = _searchResults.FirstOrDefault(product =>
                        string.Equals(product.Code, query, StringComparison.OrdinalIgnoreCase)) ??
                    _searchResults.FirstOrDefault();
        if (match is not null)
            SelectProduct(match);
    }

    private void SelectProduct(ProductRecord product)
    {
        _selectedProduct = product;
        QuantityTitleLabel.Text = product.IsSoldByWeight ? "Peso (kg)" : "Quantidade";
        var initialQty = product.IsSoldByWeight ? Math.Min(1m, product.StockQuantity) : 1m;
        SetQuantityValue(initialQty, product.IsSoldByWeight);
        _isUpdatingSearchText = true;
        ProductSearchEntry.Text = $"{product.Name} · {product.Code}";
        _isUpdatingSearchText = false;
        ProductSearchResults.IsVisible = false;
        NoProductsFoundLabel.IsVisible = false;
        CheckoutErrorLabel.IsVisible = false;
        DismissKeyboard();
    }

    private void SetQuantityValue(decimal value, bool isKilogram)
    {
        _quantity = isKilogram
            ? decimal.Round(value, 3, MidpointRounding.AwayFromZero)
            : decimal.Round(value, 0, MidpointRounding.AwayFromZero);
        _isUpdatingQuantityText = true;
        QuantityEntry.Text = ProductUnits.FormatNumber(_quantity, isKilogram);
        _isUpdatingQuantityText = false;
    }

    private void OnQuantityEntryTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_isUpdatingQuantityText)
            return;

        var isKg = _selectedProduct?.IsSoldByWeight == true;
        if (isKg)
        {
            if (MoneyParser.TryParse(e.NewTextValue, out var parsed) && parsed > 0)
                _quantity = decimal.Round(parsed, 3, MidpointRounding.AwayFromZero);
        }
        else
        {
            if (int.TryParse(e.NewTextValue?.Trim(), out var parsedInt) && parsedInt > 0)
                _quantity = parsedInt;
        }
    }

    private void OnDecreaseQuantityClicked(object? sender, EventArgs e)
    {
        var isKg = _selectedProduct?.IsSoldByWeight == true;
        var step = isKg ? 0.100m : 1m;
        var min = isKg ? 0.050m : 1m;
        if (_quantity <= min)
            return;

        var next = Math.Max(min, _quantity - step);
        SetQuantityValue(next, isKg);
    }

    private void OnIncreaseQuantityClicked(object? sender, EventArgs e)
    {
        var isKg = _selectedProduct?.IsSoldByWeight == true;
        var step = isKg ? 0.100m : 1m;

        if (_selectedProduct is not null && _quantity + step > _selectedProduct.StockQuantity)
        {
            ShowCheckoutError($"Estoque disponível de {_selectedProduct.Name}: {_selectedProduct.StockText}.");
            return;
        }

        SetQuantityValue(_quantity + step, isKg);
        CheckoutErrorLabel.IsVisible = false;
    }

    private void OnAddProductClicked(object? sender, EventArgs e)
    {
        CheckoutErrorLabel.IsVisible = false;
        if (_selectedProduct is not ProductRecord product)
        {
            ShowCheckoutError("Pesquise e selecione um produto antes de adicioná-lo.");
            return;
        }

        if (product.IsSoldByWeight)
        {
            if (!MoneyParser.TryParse(QuantityEntry.Text, out var parsedKg) || parsedKg <= 0)
            {
                ShowCheckoutError("Informe um peso válido em quilos (ex.: 0,350 ou 1,5).");
                return;
            }
            _quantity = decimal.Round(parsedKg, 3, MidpointRounding.AwayFromZero);
        }
        else
        {
            if (!int.TryParse(QuantityEntry.Text?.Trim(), out var parsedUnits) || parsedUnits <= 0)
            {
                ShowCheckoutError("Informe uma quantidade inteira válida.");
                return;
            }
            _quantity = parsedUnits;
        }

        var currentQuantity = _cart.FirstOrDefault(line => line.Product.Id == product.Id)?.Quantity ?? 0m;
        if (currentQuantity + _quantity > product.StockQuantity)
        {
            ShowCheckoutError($"Estoque disponível de {product.Name}: {product.StockText}.");
            return;
        }

        if (decimal.Round(product.Price * _quantity, 2, MidpointRounding.AwayFromZero) <= 0)
        {
            ShowCheckoutError("A quantidade informada resulta em um valor menor que R$ 0,01.");
            return;
        }

        var line = _cart.FirstOrDefault(item => item.Product.Id == product.Id);
        if (line is null)
            _cart.Add(new CartLine(product, _quantity));
        else
            line.AddQuantity(_quantity);

        _selectedProduct = null;
        QuantityTitleLabel.Text = "Quantidade";
        SetQuantityValue(1m, isKilogram: false);
        _isUpdatingSearchText = true;
        ProductSearchEntry.Text = string.Empty;
        _isUpdatingSearchText = false;
        _searchResults.Clear();
        ProductSearchResults.IsVisible = false;
        NoProductsFoundLabel.IsVisible = false;
        UpdateTotals();
        DismissKeyboard();
    }

    private void OnRemoveItemClicked(object? sender, EventArgs e)
    {
        if (sender is Button { BindingContext: CartLine line })
            _cart.Remove(line);
    }

    private void OnCashPaymentClicked(object? sender, EventArgs e) => SetPaymentMethod("Dinheiro");
    private void OnPixPaymentClicked(object? sender, EventArgs e) => SetPaymentMethod("Pix");
    private void OnCardPaymentClicked(object? sender, EventArgs e) => SetPaymentMethod("Cartão");
    private void OnPayLaterClicked(object? sender, EventArgs e) => SetPaymentMethod("Pagar depois");

    private void SetPaymentMethod(string paymentMethod)
    {
        _paymentMethod = paymentMethod;
        CashPaymentPanel.IsVisible = paymentMethod == "Dinheiro";
        PayLaterHint.IsVisible = paymentMethod == "Pagar depois";
        SelectedPaymentLabel.Text = paymentMethod == "Pagar depois"
            ? "Forma selecionada: Devedor"
            : $"Forma selecionada: {paymentMethod}";

        SetPaymentButtonStyle(CashPaymentButton, paymentMethod == "Dinheiro");
        SetPaymentButtonStyle(PixPaymentButton, paymentMethod == "Pix");
        SetPaymentButtonStyle(CardPaymentButton, paymentMethod == "Cartão");
        SetPaymentButtonStyle(PayLaterButton, paymentMethod == "Pagar depois");
        UpdateChangeDisplay();
    }

    private static void SetPaymentButtonStyle(Button button, bool isSelected)
    {
        button.BackgroundColor = isSelected ? Color.FromArgb("#EBEFE6") : Colors.White;
        button.TextColor = isSelected ? Color.FromArgb("#293F35") : Color.FromArgb("#242B28");
        button.BorderColor = isSelected ? Color.FromArgb("#52675E") : Color.FromArgb("#D7DBD2");
    }

    private void OnAmountReceivedChanged(object? sender, TextChangedEventArgs e) =>
        UpdateChangeDisplay();

    private void UpdateChangeDisplay()
    {
        if (ChangeLabel is null || ChangeSubtitleLabel is null)
            return;

        if (_paymentMethod != "Dinheiro" || string.IsNullOrWhiteSpace(AmountReceivedEntry?.Text))
        {
            ChangeLabel.Text = FormatCurrency(0);
            ChangeSubtitleLabel.Text = _paymentMethod == "Pagar depois"
                ? "Venda a prazo"
                : "Pagamento exato";
            return;
        }

        if (TryParseMoney(AmountReceivedEntry.Text, out var received))
        {
            var change = Math.Max(0, received - Total);
            ChangeLabel.Text = FormatCurrency(change);
            ChangeSubtitleLabel.Text = received >= Total
                ? $"Recebido: {FormatCurrency(received)}"
                : "Valor menor que o total";
        }
        else
        {
            ChangeLabel.Text = FormatCurrency(0);
            ChangeSubtitleLabel.Text = "Valor inválido";
        }
    }

    private async void OnReceiveClicked(object? sender, EventArgs e)
    {
        CheckoutErrorLabel.IsVisible = false;
        var employee = _authenticationService.CurrentEmployee;
        if (employee is null || !employee.IsActive)
        {
            ShowCheckoutError("Sua sessão terminou. Entre novamente para registrar a venda.");
            await Shell.Current.GoToAsync(AppRoutes.Login);
            return;
        }

        if (_cart.Count == 0)
        {
            ShowCheckoutError("Adicione pelo menos um produto à venda.");
            return;
        }

        var paymentMethod = _paymentMethod;
        var customerName = string.Empty;
        if (paymentMethod == "Pagar depois")
        {
            var selectedName = await PickCustomerNameAsync();
            if (selectedName is null)
                return;
            customerName = selectedName;
            if (string.IsNullOrWhiteSpace(customerName))
            {
                ShowCheckoutError("Informe o nome do cliente para registrar a venda a prazo.");
                return;
            }
        }

        var amountPaid = Total;
        if (paymentMethod == "Dinheiro" && !string.IsNullOrWhiteSpace(AmountReceivedEntry.Text))
        {
            if (!TryParseMoney(AmountReceivedEntry.Text, out amountPaid) || amountPaid < Total)
            {
                ShowCheckoutError("O valor recebido precisa ser igual ou maior que o total (ou deixe em branco para valor exato).");
                return;
            }
        }

        try
        {
            var sale = await _commerceService.CreateSaleAsync(new SaleInput
            {
                CustomerName = customerName,
                CustomerDocument = CustomerDocumentEntry.Text ?? string.Empty,
                PaymentMethod = paymentMethod,
                AmountPaid = amountPaid,
                Items = _cart.Select(line => new SaleLineInput
                {
                    ProductId = line.Product.Id,
                    Quantity = line.Quantity
                }).ToList()
            }, employee.Name);

            var saleItems = await _commerceService.GetSaleItemsAsync(sale.Id);
            var storeProfile = StoreProfileService.Load();
            var invoiceText = FiscalReceiptFormatter.FormatSaleInvoice(storeProfile, sale, saleItems);

            _cart.Clear();
            AmountReceivedEntry.Text = string.Empty;
            CustomerDocumentEntry.Text = string.Empty;
            await RefreshProductsAsync();

            var action = await DisplayActionSheetAsync(
                $"Nota Fiscal · Venda {sale.SaleNumber}",
                "Fechar",
                null,
                "Ver nota fiscal completa",
                "Compartilhar / Imprimir nota fiscal");

            if (action == "Ver nota fiscal completa")
            {
                var shareAfterView = await DisplayAlertAsync(
                    $"Nota Fiscal · {sale.SaleNumber}",
                    invoiceText,
                    "Compartilhar / Imprimir",
                    "Fechar");
                if (shareAfterView)
                {
                    await ShareInvoiceAsync($"Nota Fiscal {sale.SaleNumber}", invoiceText);
                }
            }
            else if (action == "Compartilhar / Imprimir nota fiscal")
            {
                await ShareInvoiceAsync($"Nota Fiscal {sale.SaleNumber}", invoiceText);
            }

            if (employee.Role != EmployeeRoles.Seller)
            {
                await Shell.Current.GoToAsync(AppRoutes.Sales, false);
            }
        }
        catch (ArgumentException exception)
        {
            ShowCheckoutError(exception.Message);
        }
        catch (InvalidOperationException exception)
        {
            ShowCheckoutError(exception.Message);
            await RefreshProductsAsync();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Falha ao registrar venda no banco SQLite.");
            ShowCheckoutError("Não foi possível registrar a venda. Tente novamente.");
        }
    }

    /// <summary>
    /// Permite escolher um cliente que já tem conta (para somar a dívida) ou digitar um novo nome.
    /// Retorna null se o usuário cancelar.
    /// </summary>
    private async Task<string?> PickCustomerNameAsync()
    {
        const string newCustomerOption = "＋ Novo cliente";
        IReadOnlyList<string> existingNames = [];
        try
        {
            existingNames = await _commerceService.GetCreditCustomerNamesAsync();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Falha ao carregar clientes existentes; seguindo com digitação manual.");
        }

        if (existingNames.Count > 0)
        {
            var options = new[] { newCustomerOption }.Concat(existingNames).ToArray();
            var choice = await DisplayActionSheetAsync(
                "Adicionar na conta de qual cliente?",
                "Cancelar",
                null,
                options);
            if (choice is null || choice == "Cancelar")
                return null;
            if (choice != newCustomerOption)
                return choice;
        }

        return await DisplayPromptAsync(
            "Identificar cliente",
            "Informe o nome da pessoa responsável pela dívida.\nSe o nome já existir, a venda será somada à conta dele.",
            "Continuar",
            "Cancelar",
            "Nome do cliente",
            maxLength: 120,
            keyboard: Keyboard.Text);
    }

    private async Task RefreshProductsAsync()
    {
        var products = await _commerceService.GetProductsAsync(availableOnly: true);
        _loadedProductsVersion = _commerceService.DataVersion;
        _availableProducts.Clear();
        _availableProducts.AddRange(products);
        FilterProducts(ProductSearchEntry.Text);
    }

    private void UpdateTotals()
    {
        var count = _cart.Count;
        EmptyCartLabel.IsVisible = count == 0;
        CartCountLabel.Text = $"{count} {(count == 1 ? "item" : "itens")}";
        CartSummaryLabel.Text = CartCountLabel.Text;
        TotalLabel.Text = FormatCurrency(Total);
        UpdateChangeDisplay();
    }

    private void DismissKeyboard()
    {
        ProductSearchEntry.IsEnabled = false;
        ProductSearchEntry.IsEnabled = true;
        ProductSearchEntry.Unfocus();
        QuantityEntry.Unfocus();
        AmountReceivedEntry.Unfocus();
#if ANDROID
        var activity = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity;
        var token = activity?.CurrentFocus?.WindowToken ?? activity?.Window?.DecorView?.WindowToken;
        if (activity?.GetSystemService(Android.Content.Context.InputMethodService) is Android.Views.InputMethods.InputMethodManager imm &&
            token is not null)
        {
            imm.HideSoftInputFromWindow(token, Android.Views.InputMethods.HideSoftInputFlags.None);
        }
        activity?.CurrentFocus?.ClearFocus();
#endif
    }

    private void ShowCheckoutError(string message)
    {
        CheckoutErrorLabel.Text = message;
        CheckoutErrorLabel.IsVisible = true;
    }

    private static async Task ShareInvoiceAsync(string title, string invoiceText)
    {
        var shell = Shell.Current as AppShell;
        try
        {
            if (shell is not null)
                shell.SuppressAutoSignOut = true;

            await Share.Default.RequestAsync(new ShareTextRequest
            {
                Title = title,
                Text = invoiceText
            });
        }
        finally
        {
            if (shell is not null)
                shell.SuppressAutoSignOut = false;
        }
    }

    private static bool TryParseMoney(string? value, out decimal amount)
    {
        return MoneyParser.TryParse(value, out amount);
    }
}
