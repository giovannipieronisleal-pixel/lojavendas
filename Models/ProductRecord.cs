using System.Globalization;
using SQLite;

namespace lojavendas.Models;

public static class ProductUnits
{
    public const string Unit = "un";
    public const string Kilogram = "kg";

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    public static bool IsKilogram(string? saleUnit) =>
        string.Equals(saleUnit?.Trim(), Kilogram, StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string? saleUnit) =>
        IsKilogram(saleUnit) ? Kilogram : Unit;

    public static string FormatQuantity(decimal quantity, bool isKilogram) =>
        isKilogram
            ? $"{quantity.ToString("0.###", PtBr)} kg"
            : $"{decimal.Round(quantity, 0, MidpointRounding.AwayFromZero).ToString("0", PtBr)} un.";

    public static string FormatNumber(decimal quantity, bool isKilogram) =>
        isKilogram
            ? quantity.ToString("0.###", PtBr)
            : decimal.Round(quantity, 0, MidpointRounding.AwayFromZero).ToString("0", PtBr);
}

public static class ProductCategories
{
    public static readonly IReadOnlyList<string> Suggested =
    [
        "Mercearia e Alimentos em Geral",
        "Biscoitos, Doces e Snacks",
        "Bebidas",
        "Cervejas e Bebidas Alcoólicas",
        "Frios e Laticínios",
        "Açougue e Congelados",
        "Padaria e Matinais",
        "Hortifruti",
        "Temperos e Molhos",
        "Perfumes e Importados",
        "Higiene, Beleza e Cosméticos",
        "Roupas, Calçados e Acessórios",
        "Limpeza",
        "Bebê e Infantil",
        "Eletrônicos e Celulares",
        "Colas, Fitas e Adesivos",
        "Ferramentas e Construção",
        "Elétrica e Iluminação",
        "Hidráulica e Jardim",
        "Brinquedos e Jogos",
        "Papelaria e Escritório",
        "Utilidades Domésticas e Bazar",
        "Descartáveis e Embalagens",
        "Automotivo",
        "Festas e Presentes",
        "Cama, Mesa e Banho",
        "Esporte, Pesca e Lazer",
        "Pet Shop e Rações",
        "Saúde e Farmácia",
        "Conveniência e Tabacaria",
        "Outros / Geral"
    ];

    public static IReadOnlyList<string> BuildAvailableCategories(IEnumerable<ProductRecord>? existingProducts = null)
    {
        var result = new List<string>(Suggested);
        var seen = new HashSet<string>(Suggested, StringComparer.OrdinalIgnoreCase);

        if (existingProducts is not null)
        {
            var customCategories = existingProducts
                .Select(p => p.Category?.Trim())
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c!)
                .OrderBy(c => c, StringComparer.CurrentCultureIgnoreCase);

            foreach (var category in customCategories)
            {
                if (seen.Add(category))
                    result.Add(category);
            }
        }

        return result;
    }
}

[Table("Products")]
public sealed class ProductRecord
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }

    [MaxLength(120)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(64), Unique]
    public string Code { get; set; } = string.Empty;

    [MaxLength(80)]
    public string Category { get; set; } = string.Empty;

    [MaxLength(8)]
    public string SaleUnit { get; set; } = ProductUnits.Unit;

    public long PriceInCents { get; set; }

    /// <summary>Coluna legada mantida para compatibilidade com bancos já existentes.</summary>
    public int Stock { get; set; }

    /// <summary>Estoque em milésimos (1 un = 1000; 1,000 kg = 1000 gramas).</summary>
    public long StockInGrams { get; set; }

    [Ignore]
    public bool IsSoldByWeight => ProductUnits.IsKilogram(SaleUnit);

    [Ignore]
    public decimal Price
    {
        get => PriceInCents / 100m;
        set => PriceInCents = decimal.ToInt64(decimal.Round(value * 100m, 0, MidpointRounding.AwayFromZero));
    }

    [Ignore]
    public decimal StockQuantity
    {
        get => StockInGrams > 0 || Stock == 0 ? StockInGrams / 1000m : Stock;
        set
        {
            var clamped = Math.Max(0m, value);
            StockInGrams = decimal.ToInt64(decimal.Round(clamped * 1000m, 0, MidpointRounding.AwayFromZero));
            Stock = (int)decimal.Round(clamped, 0, MidpointRounding.AwayFromZero);
        }
    }

    [Ignore]
    public string PriceText => IsSoldByWeight
        ? $"{Price.ToString("C", PtBr)}/kg"
        : Price.ToString("C", PtBr);

    [Ignore]
    public string StockText => ProductUnits.FormatQuantity(StockQuantity, IsSoldByWeight);

    [Ignore]
    public string CategoryDisplay => string.IsNullOrWhiteSpace(Category) ? "Outros / Geral" : Category;

    [Ignore]
    public string CodeAndCategoryText => string.IsNullOrWhiteSpace(Category)
        ? Code
        : $"{Code}  ·  {Category}";

    [Ignore]
    public string AvailabilityText => StockQuantity <= 0
        ? "Sem estoque"
        : (IsSoldByWeight ? StockQuantity < 2m : StockQuantity < 10m)
            ? "Estoque baixo"
            : "Disponível";
}

public sealed class ProductInput
{
    public string Name { get; init; } = string.Empty;
    public string Code { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string SaleUnit { get; init; } = ProductUnits.Unit;
    public decimal Price { get; init; }
    public decimal Stock { get; init; }
}
