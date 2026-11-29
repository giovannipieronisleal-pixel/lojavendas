namespace lojavendas.Models;

/// <summary>
/// Dados cadastrais e fiscais da loja exibidos no menu e no cabeçalho das notas/cupons de venda.
/// </summary>
public sealed class StoreProfile
{
    public string Name { get; init; } = "Loja Centro";
    public string LegalName { get; init; } = string.Empty;
    public string Cnpj { get; init; } = string.Empty;
    public string StateRegistration { get; init; } = string.Empty;
    public string MunicipalRegistration { get; init; } = string.Empty;
    public string Address { get; init; } = string.Empty;
    public string CityState { get; init; } = string.Empty;
    public string Phone { get; init; } = string.Empty;
    public string FooterMessage { get; init; } = "Obrigado pela preferência!";

    public string FormattedCnpj => FormatCnpj(Cnpj);

    public string SidebarSubtitle => string.IsNullOrWhiteSpace(Cnpj)
        ? "Toque para informações da loja e CNPJ"
        : $"CNPJ: {FormattedCnpj}";

    public static string OnlyDigits(string? value) =>
        new((value ?? string.Empty).Where(char.IsDigit).ToArray());

    public static string FormatCnpj(string? value)
    {
        var digits = OnlyDigits(value);
        if (digits.Length == 14)
        {
            return $"{digits[..2]}.{digits[2..5]}.{digits[5..8]}/{digits[8..12]}-{digits[12..14]}";
        }

        return (value ?? string.Empty).Trim();
    }

    public static bool IsValidCnpjOrEmpty(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return true;

        var digits = OnlyDigits(value);
        return digits.Length == 14;
    }
}
