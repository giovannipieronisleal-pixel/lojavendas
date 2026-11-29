using System.Globalization;
using System.Text;
using lojavendas.Models;

namespace lojavendas.Services;

/// <summary>
/// Formata o cupom / nota fiscal de venda com cabeçalho completo da loja (Nome, Razão Social, CNPJ, IE, Endereço)
/// e os itens discriminados da compra.
/// </summary>
public static class FiscalReceiptFormatter
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    public static string FormatSaleInvoice(
        StoreProfile store,
        SaleRecord sale,
        IReadOnlyList<SaleItemRecord> items)
    {
        var sb = new StringBuilder();
        var lineSeparator = new string('─', 38);

        sb.AppendLine(store.Name.ToUpperInvariant());
        if (!string.IsNullOrWhiteSpace(store.LegalName) &&
            !string.Equals(store.LegalName, store.Name, StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine($"Razão Social: {store.LegalName}");
        }

        sb.AppendLine($"CNPJ: {(string.IsNullOrWhiteSpace(store.Cnpj) ? "Não informado" : store.FormattedCnpj)}");

        if (!string.IsNullOrWhiteSpace(store.StateRegistration))
            sb.AppendLine($"IE: {store.StateRegistration}");
        if (!string.IsNullOrWhiteSpace(store.MunicipalRegistration))
            sb.AppendLine($"IM: {store.MunicipalRegistration}");
        if (!string.IsNullOrWhiteSpace(store.Address))
            sb.AppendLine(store.Address);
        if (!string.IsNullOrWhiteSpace(store.CityState))
            sb.AppendLine(store.CityState);
        if (!string.IsNullOrWhiteSpace(store.Phone))
            sb.AppendLine($"Tel: {store.Phone}");

        sb.AppendLine(lineSeparator);
        sb.AppendLine("NOTA / CUPOM FISCAL DE VENDA");
        sb.AppendLine($"Nº Venda: {sale.SaleNumber}   Data: {sale.CreatedAtText}");
        sb.AppendLine($"Cliente: {sale.CustomerDisplay}");
        if (!string.IsNullOrWhiteSpace(sale.CustomerDocument))
            sb.AppendLine($"CPF/CNPJ consumidor: {sale.CustomerDocument}");
        sb.AppendLine($"Atendente: {sale.SellerName}");
        sb.AppendLine(lineSeparator);
        sb.AppendLine("ITENS DA COMPRA");

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var qtyText = ProductUnits.FormatQuantity(item.QuantityDecimal, item.IsSoldByWeight);
            var unitLabel = item.IsSoldByWeight ? "/kg" : "/un.";
            sb.AppendLine($"{i + 1:00}. {item.ProductName}");
            sb.AppendLine($"    {qtyText} x {FormatCurrency(item.UnitPrice)}{unitLabel} = {FormatCurrency(item.Subtotal)}");
        }

        sb.AppendLine(lineSeparator);
        sb.AppendLine($"TOTAL DA COMPRA: {FormatCurrency(sale.Total)}");
        sb.AppendLine($"Forma de pagamento: {sale.PaymentMethod}");

        if (sale.Status == "Pendente")
        {
            sb.AppendLine($"Situação: A PRAZO (Em aberto: {FormatCurrency(sale.Total - sale.AmountPaid)})");
            if (sale.AmountPaid > 0)
                sb.AppendLine($"Valor já abatido: {FormatCurrency(sale.AmountPaid)}");
        }
        else
        {
            sb.AppendLine($"Valor pago: {FormatCurrency(sale.AmountPaid)}");
            sb.AppendLine($"Troco: {FormatCurrency(sale.Change)}");
        }

        if (!string.IsNullOrWhiteSpace(store.FooterMessage))
        {
            sb.AppendLine(lineSeparator);
            sb.AppendLine(store.FooterMessage);
        }

        return sb.ToString().TrimEnd();
    }

    private static string FormatCurrency(decimal value) =>
        value.ToString("C", PtBr);
}
