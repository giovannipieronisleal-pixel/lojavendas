using System.Collections.ObjectModel;
using lojavendas.Models;
using lojavendas.Services;
using Microsoft.Extensions.Logging;

namespace lojavendas.Pages;

public partial class ProductsPage : ContentPage
{
    private readonly CommerceService _commerceService;
    private readonly BarcodeProductLookupService _lookupService;
    private readonly ILogger<ProductsPage> _logger;
    private IReadOnlyList<ProductRecord> _allProducts = [];
    private string? _selectedCategoryFilter;
    private int _loadedVersion = -1;

    public ProductsPage(
        CommerceService commerceService,
        BarcodeProductLookupService lookupService,
        ILogger<ProductsPage> logger)
    {
        InitializeComponent();
        _commerceService = commerceService;
        _lookupService = lookupService;
        _logger = logger;
        BindingContext = this;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (_loadedVersion == _commerceService.DataVersion)
            return;

        await Task.Yield();
        await LoadProductsAsync();
    }

    private async Task LoadProductsAsync()
    {
        try
        {
            _allProducts = await _commerceService.GetProductsAsync();
            _loadedVersion = _commerceService.DataVersion;

            ProductCountLabel.Text = _allProducts.Count.ToString();
            var totalUnits = _allProducts.Where(p => !p.IsSoldByWeight).Sum(p => p.StockQuantity);
            var totalKg = _allProducts.Where(p => p.IsSoldByWeight).Sum(p => p.StockQuantity);
            StockCountLabel.Text = totalKg > 0
                ? $"{totalUnits:0} un. · {ProductUnits.FormatQuantity(totalKg, isKilogram: true)}"
                : $"{totalUnits:0} un.";
            LowStockCountLabel.Text = _allProducts.Count(product =>
                product.StockQuantity > 0 &&
                (product.IsSoldByWeight ? product.StockQuantity < 2m : product.StockQuantity < 10m)).ToString();
            OutOfStockCountLabel.Text = _allProducts.Count(product => product.StockQuantity <= 0).ToString();

            ApplyFilter();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Falha ao carregar o catálogo local de produtos.");
            await DisplayAlertAsync("Erro ao carregar produtos", "Não foi possível carregar o catálogo local.", "OK");
        }
    }

    private void OnProductFilterTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (ClearProductFilterButton is not null)
            ClearProductFilterButton.IsVisible = !string.IsNullOrEmpty(e.NewTextValue);
        ApplyFilter();
    }

    private void OnClearProductFilterClicked(object? sender, EventArgs e)
    {
        ProductFilterEntry.Text = string.Empty;
        if (ClearProductFilterButton is not null)
            ClearProductFilterButton.IsVisible = false;
        ApplyFilter();
    }

    private async void OnCategoryFilterClicked(object? sender, EventArgs e)
    {
        const string allOption = "Todas as categorias";
        var usedCategories = _allProducts
            .Select(p => p.CategoryDisplay)
            .GroupBy(c => c, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => $"{g.First()} ({g.Count()})")
            .ToList();

        var categoryMap = _allProducts
            .Select(p => p.CategoryDisplay)
            .GroupBy(c => c, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => $"{g.First()} ({g.Count()})", g => g.First(), StringComparer.Ordinal);

        // Se ainda não houver produtos, mostra também as categorias padrão da loja.
        if (usedCategories.Count == 0)
        {
            foreach (var suggested in ProductCategories.Suggested)
            {
                usedCategories.Add(suggested);
                categoryMap[suggested] = suggested;
            }
        }

        var options = new[] { allOption }.Concat(usedCategories).ToArray();
        var chosen = await DisplayActionSheetAsync(
            "Filtrar por categoria",
            "Cancelar",
            null,
            options);

        if (string.IsNullOrWhiteSpace(chosen) || chosen == "Cancelar")
            return;

        if (chosen == allOption)
        {
            _selectedCategoryFilter = null;
            CategoryFilterButton.Text = "Categoria: Todas ▾";
        }
        else if (categoryMap.TryGetValue(chosen, out var categoryName))
        {
            _selectedCategoryFilter = categoryName;
            CategoryFilterButton.Text = $"{categoryName} ▾";
        }

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var query = ProductFilterEntry?.Text?.Trim();
        IEnumerable<ProductRecord> source = _allProducts;

        if (!string.IsNullOrWhiteSpace(_selectedCategoryFilter))
        {
            source = source.Where(product =>
                string.Equals(product.CategoryDisplay, _selectedCategoryFilter, StringComparison.OrdinalIgnoreCase));
        }

        var filtered = string.IsNullOrEmpty(query)
            ? source.ToList()
            : source
                .Where(product =>
                    product.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    product.Code.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    product.CategoryDisplay.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();

        BindableLayout.SetItemsSource(ProductsListContainer, filtered);
        EmptyStateLayout.IsVisible = filtered.Count == 0;
        ProductListCountLabel.Text = string.IsNullOrWhiteSpace(_selectedCategoryFilter)
            ? $"Todos os produtos  {filtered.Count}"
            : $"{_selectedCategoryFilter}  {filtered.Count}";
    }

    private async void OnScanFilterBarcodeClicked(object? sender, EventArgs e)
    {
        var scannedCode = await BarcodeScannerPage.ScanAsync(
            this,
            "Localizar ou cadastrar produto",
            "Aponte a câmera para o código de barras do produto.");

        if (string.IsNullOrWhiteSpace(scannedCode))
            return;

        var code = scannedCode.Trim();
        var existing = _allProducts.FirstOrDefault(p =>
                           string.Equals(p.Code.Trim(), code, StringComparison.OrdinalIgnoreCase)) ??
                       BarcodeProductLookupService.TryMatchScaleBarcodeProduct(code, _allProducts);

        if (existing is not null)
        {
            ProductFilterEntry.Text = existing.Code;
            return;
        }

        var shouldRegister = await DisplayAlertAsync(
            "Produto ainda não cadastrado",
            $"O código {code} ainda não está no catálogo.\nDeseja cadastrá-lo agora preenchendo o nome automaticamente?",
            "Cadastrar produto",
            "Apenas filtrar");

        if (!shouldRegister)
        {
            ProductFilterEntry.Text = code;
            return;
        }

        await OpenCreateProductModalAsync(code);
    }

    private async void OnNewProductClicked(object? sender, EventArgs e) =>
        await OpenCreateProductModalAsync(initialBarcode: null);

    private async Task OpenCreateProductModalAsync(string? initialBarcode)
    {
        var editor = new ProductEditorPage(_lookupService, _allProducts, initialBarcode);
        await Navigation.PushModalAsync(editor);
        var input = await editor.Completion;
        if (input is null)
            return;

        try
        {
            await _commerceService.CreateProductAsync(input);
            await LoadProductsAsync();
        }
        catch (ArgumentException exception)
        {
            await DisplayAlertAsync("Dados inválidos", exception.Message, "OK");
        }
        catch (InvalidOperationException exception)
        {
            await DisplayAlertAsync("Não foi possível salvar", exception.Message, "OK");
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Falha ao salvar produto no banco SQLite.");
            await DisplayAlertAsync("Erro ao salvar produto", "O produto não foi salvo no banco local.", "OK");
        }
    }

    private async void OnEditProductClicked(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: ProductRecord product })
            return;

        var editor = new ProductEditorPage(product, _lookupService, _allProducts);
        await Navigation.PushModalAsync(editor);
        var input = await editor.Completion;
        if (input is null)
            return;

        try
        {
            await _commerceService.UpdateProductAsync(product.Id, input);
            await LoadProductsAsync();
        }
        catch (ArgumentException exception)
        {
            await DisplayAlertAsync("Dados inválidos", exception.Message, "OK");
        }
        catch (InvalidOperationException exception)
        {
            await DisplayAlertAsync("Não foi possível salvar", exception.Message, "OK");
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Falha ao atualizar o produto {ProductCode}.", product.Code);
            await DisplayAlertAsync("Erro ao salvar produto", "As alterações não foram salvas no banco local.", "OK");
        }
    }

    private async void OnAddStockClicked(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: ProductRecord product })
            return;

        var isKg = product.IsSoldByWeight;
        var promptMessage = isKg
            ? $"{product.Name}\nEstoque atual: {product.StockText}\nQuantos quilos (kg) chegaram? (ex.: 2,5 ou 0,500)"
            : $"{product.Name}\nEstoque atual: {product.StockText}\nQuantas unidades chegaram?";

        var quantityText = await DisplayPromptAsync(
            "Adicionar ao estoque",
            promptMessage,
            "Adicionar",
            "Cancelar",
            isKg ? "Ex.: 2,5" : "Quantidade",
            maxLength: 10,
            keyboard: Keyboard.Numeric);
        if (quantityText is null)
            return;

        decimal quantity;
        if (isKg)
        {
            if (!MoneyParser.TryParse(quantityText, out quantity) || quantity <= 0)
            {
                await DisplayAlertAsync("Quantidade inválida", "Informe um peso em quilos maior que zero (ex.: 2,5 ou 0,500).", "OK");
                return;
            }
            quantity = decimal.Round(quantity, 3, MidpointRounding.AwayFromZero);
        }
        else
        {
            if (!int.TryParse(quantityText.Trim(), out var intQuantity) || intQuantity <= 0)
            {
                await DisplayAlertAsync("Quantidade inválida", "Informe um número inteiro maior que zero.", "OK");
                return;
            }
            quantity = intQuantity;
        }

        try
        {
            var updated = await _commerceService.AddStockAsync(product.Id, quantity);
            await LoadProductsAsync();
            await DisplayAlertAsync("Estoque atualizado", $"{updated.Name}: agora com {updated.StockText}", "OK");
        }
        catch (ArgumentException exception)
        {
            await DisplayAlertAsync("Quantidade inválida", exception.Message, "OK");
        }
        catch (InvalidOperationException exception)
        {
            await DisplayAlertAsync("Não foi possível atualizar", exception.Message, "OK");
            await LoadProductsAsync();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Falha ao adicionar estoque ao produto {ProductCode}.", product.Code);
            await DisplayAlertAsync("Erro ao atualizar estoque", "O estoque não foi atualizado no banco local.", "OK");
        }
    }

    private async void OnExportExcelClicked(object? sender, EventArgs e)
    {
        try
        {
            var products = await _commerceService.GetProductsAsync();
            if (products.Count == 0)
            {
                await DisplayAlertAsync("Catálogo vazio", "Cadastre pelo menos um produto antes de exportar a planilha.", "OK");
                return;
            }

            var fileName = $"produtos-{DateTime.Now:yyyyMMdd-HHmmss}.xlsx";
            var exportPath = Path.Combine(FileSystem.CacheDirectory, fileName);
            ProductSpreadsheetService.WriteXlsx(exportPath, products);

            var shell = Shell.Current as AppShell;
            try
            {
                if (shell is not null)
                    shell.SuppressAutoSignOut = true;

                await Share.Default.RequestAsync(new ShareFileRequest
                {
                    Title = "Exportar planilha de produtos",
                    File = new ShareFile(exportPath)
                });
            }
            finally
            {
                if (shell is not null)
                    shell.SuppressAutoSignOut = false;
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Falha ao exportar planilha de produtos.");
            await DisplayAlertAsync("Erro ao exportar", "Não foi possível gerar ou compartilhar a planilha de produtos.", "OK");
        }
    }

    private async void OnImportExcelClicked(object? sender, EventArgs e)
    {
        var shell = Shell.Current as AppShell;
        FileResult? pickedFile;
        try
        {
            if (shell is not null)
                shell.SuppressAutoSignOut = true;

            var fileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
            {
                [DevicePlatform.WinUI] = [".xlsx", ".csv"],
                [DevicePlatform.Android] = [
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    "text/csv",
                    "text/comma-separated-values",
                    "application/csv",
                    "application/vnd.ms-excel"
                ],
                [DevicePlatform.iOS] = ["org.openxmlformats.spreadsheetml.sheet", "public.comma-separated-values-text"],
                [DevicePlatform.MacCatalyst] = ["org.openxmlformats.spreadsheetml.sheet", "public.comma-separated-values-text"]
            });

            pickedFile = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = "Selecione a planilha de produtos (.xlsx ou .csv)",
                FileTypes = fileTypes
            });
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Falha ao selecionar planilha de produtos.");
            await DisplayAlertAsync("Erro ao abrir arquivo", "Não foi possível abrir o seletor de arquivos.", "OK");
            return;
        }
        finally
        {
            if (shell is not null)
                shell.SuppressAutoSignOut = false;
        }

        if (pickedFile is null)
            return;

        try
        {
            await using var stream = await pickedFile.OpenReadAsync();
            var items = ProductSpreadsheetService.ReadProducts(stream, pickedFile.FileName);
            var (created, updated) = await _commerceService.ImportProductsAsync(items);
            await LoadProductsAsync();
            await DisplayAlertAsync(
                "Planilha importada",
                $"Importação concluída com sucesso!\nNovos produtos: {created}\nProdutos atualizados: {updated}",
                "OK");
        }
        catch (ArgumentException exception)
        {
            await DisplayAlertAsync("Planilha inválida", exception.Message, "OK");
        }
        catch (InvalidOperationException exception)
        {
            await DisplayAlertAsync("Não foi possível importar", exception.Message, "OK");
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Falha ao importar planilha de produtos.");
            await DisplayAlertAsync(
                "Erro ao importar planilha",
                "Verifique se o arquivo é uma planilha Excel (.xlsx) ou CSV (.csv) com as colunas: Nome, Código, Categoria, Preço e Estoque.",
                "OK");
        }
    }
}
