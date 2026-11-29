using System.Globalization;
using lojavendas.Models;
using lojavendas.Services;
using Microsoft.Extensions.Logging;

namespace lojavendas.Pages;

public partial class SalesPage : ContentPage
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    private readonly CommerceService _commerceService;
    private readonly ILogger<SalesPage> _logger;
    private int _loadedVersion = -1;

    public SalesPage(CommerceService commerceService, ILogger<SalesPage> logger)
    {
        InitializeComponent();
        _commerceService = commerceService;
        _logger = logger;
        BindingContext = this;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (_loadedVersion == _commerceService.DataVersion)
            return;

        await Task.Yield();
        try
        {
            var sales = await _commerceService.GetSalesAsync();
            _loadedVersion = _commerceService.DataVersion;
            BindableLayout.SetItemsSource(SalesListContainer, sales);

            var completed = sales.Where(sale => sale.Status == "Concluída").ToList();
            var pending = sales.Where(sale => sale.Status == "Pendente").ToList();
            var totalReceived = sales.Sum(sale => sale.Status == "Concluída" ? sale.Total : sale.AmountPaid);

            RevenueLabel.Text = totalReceived.ToString("C", PtBr);
            CompletedCountLabel.Text = completed.Count.ToString();
            PendingTotalLabel.Text = pending.Sum(sale => sale.Total - sale.AmountPaid).ToString("C", PtBr);
            PendingCountLabel.Text = $"{pending.Count} vendas pendentes";
            SalesListTitle.Text = $"Vendas registradas  {sales.Count}";
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Falha ao carregar o histórico local de vendas.");
            await DisplayAlertAsync("Erro ao carregar vendas", "Não foi possível consultar o histórico local.", "OK");
        }
    }

    private async void OnRegisterSaleClicked(object? sender, EventArgs e) =>
        await Shell.Current.GoToAsync(AppRoutes.Checkout, false);

    private async void OnDebtorsClicked(object? sender, EventArgs e) =>
        await Shell.Current.GoToAsync(AppRoutes.Debtors, false);

    private async void OnViewInvoiceClicked(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: SaleRecord sale })
            return;

        try
        {
            var items = await _commerceService.GetSaleItemsAsync(sale.Id);
            var storeProfile = StoreProfileService.Load();
            var invoiceText = FiscalReceiptFormatter.FormatSaleInvoice(storeProfile, sale, items);

            var share = await DisplayAlertAsync(
                $"Nota Fiscal · {sale.SaleNumber}",
                invoiceText,
                "Compartilhar / Imprimir",
                "Fechar");

            if (share)
            {
                var shell = Shell.Current as AppShell;
                try
                {
                    if (shell is not null)
                        shell.SuppressAutoSignOut = true;

                    await Share.Default.RequestAsync(new ShareTextRequest
                    {
                        Title = $"Nota Fiscal {sale.SaleNumber}",
                        Text = invoiceText
                    });
                }
                finally
                {
                    if (shell is not null)
                        shell.SuppressAutoSignOut = false;
                }
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Falha ao exibir a nota fiscal da venda {SaleNumber}.", sale.SaleNumber);
            await DisplayAlertAsync("Erro na nota fiscal", "Não foi possível gerar a nota fiscal desta venda.", "OK");
        }
    }
}
