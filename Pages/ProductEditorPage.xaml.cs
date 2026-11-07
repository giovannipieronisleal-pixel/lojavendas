using System.Globalization;
using lojavendas.Models;

namespace lojavendas.Pages;

public partial class ProductEditorPage : ContentPage
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    private readonly TaskCompletionSource<ProductInput?> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool _isEditing;
    private string _saleUnit = ProductUnits.Unit;

    public ProductEditorPage()
    {
        InitializeComponent();
        SetSaleUnit(ProductUnits.Unit);
    }

    /// <summary>
    /// Abre o editor preenchido com os dados de um produto existente.
    /// </summary>
    public ProductEditorPage(ProductRecord product) : this()
    {
        _isEditing = true;
        TitleLabel.Text = "Editar produto";
        SubtitleLabel.Text = "Altere as informações, o preço ou corrija o estoque.";
        NameEntry.Text = product.Name;
        CodeEntry.Text = product.Code;
        CategoryEntry.Text = product.Category;
        PriceEntry.Text = product.Price.ToString("0.00", PtBr);
        SetSaleUnit(product.SaleUnit);
        StockEntry.Text = ProductUnits.FormatNumber(product.StockQuantity, product.IsSoldByWeight);
    }

    public Task<ProductInput?> Completion => _completion.Task;

    private void OnUnitModeClicked(object? sender, EventArgs e) =>
        SetSaleUnit(ProductUnits.Unit);

    private void OnKilogramModeClicked(object? sender, EventArgs e) =>
        SetSaleUnit(ProductUnits.Kilogram);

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
        _completion.TrySetResult(null);
        await Navigation.PopModalAsync();
    }
}
