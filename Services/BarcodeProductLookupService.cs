using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using lojavendas.Models;

namespace lojavendas.Services;

public sealed record BarcodeProductSuggestion(
    string Code,
    string Name,
    string Category,
    string SuggestedSaleUnit,
    string Source);

/// <summary>
/// Consulta bases públicas gratuitas (Open Food Facts, Open Beauty Facts, Open Products Facts,
/// Open Pet Food Facts e UPCitemdb) para sugerir nome e categoria a partir do código de barras,
/// além de reconhecer etiquetas de balança (prefixo 2) usadas em frios, padaria e açougue.
/// </summary>
public sealed class BarcodeProductLookupService
{
    private static readonly HttpClient SharedHttpClient = CreateHttpClient();
    private readonly ConcurrentDictionary<string, BarcodeProductSuggestion> _cache = new(StringComparer.OrdinalIgnoreCase);

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(6)
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SuaLojaApp", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    public async Task<BarcodeProductSuggestion?> LookupAsync(string? rawBarcode, CancellationToken cancellationToken = default)
    {
        var code = rawBarcode?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(code))
            return null;

        if (_cache.TryGetValue(code, out var cached))
            return cached;

        // Etiqueta de balança padrão EAN-13 iniciada por 2 (frios/açougue/padaria pesados na hora)
        if (IsVariableWeightScaleBarcode(code))
            return new BarcodeProductSuggestion(code, string.Empty, "Frios e Laticínios", ProductUnits.Kilogram, "Etiqueta de balança");

        // 1) Base principal: Open Food Facts (bebidas, alimentos, mercearia, laticínios, frios embalados)
        var foodResult = await QueryOpenFactsAsync(
            "https://world.openfoodfacts.org",
            "Open Food Facts",
            defaultCategory: "Mercearia",
            code,
            cancellationToken);
        if (foodResult is not null)
        {
            _cache[code] = foodResult;
            return foodResult;
        }

        // 2) Bases irmãs em paralelo: Higiene/Beleza, Limpeza/Produtos Gerais e Pet
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var secondaryTasks = new[]
        {
            QueryOpenFactsAsync("https://world.openbeautyfacts.org", "Open Beauty Facts", "Higiene e Beleza", code, linkedCts.Token),
            QueryOpenFactsAsync("https://world.openproductsfacts.org", "Open Products Facts", "Geral", code, linkedCts.Token),
            QueryOpenFactsAsync("https://world.openpetfoodfacts.org", "Open Pet Food Facts", "Pet", code, linkedCts.Token)
        };

        try
        {
            var completed = await Task.WhenAll(secondaryTasks);
            var match = completed.FirstOrDefault(item => item is not null);
            if (match is not null)
            {
                _cache[code] = match;
                return match;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignora falhas de rede individuais e tenta o fallback.
        }

        // 3) Fallback geral gratuito sem chave: UPCitemdb (utilidades, importados, eletrônicos, bazar)
        var upcResult = await QueryUpcItemDbAsync(code, cancellationToken);
        if (upcResult is not null)
        {
            _cache[code] = upcResult;
            return upcResult;
        }

        return null;
    }

    /// <summary>
    /// Verifica se o código lido é uma etiqueta EAN-13 de balança (iniciada com '2') e tenta
    /// localizar no catálogo local o produto vendido por quilo pelo código interno (PLU de 4 a 6 dígitos).
    /// </summary>
    public static ProductRecord? TryMatchScaleBarcodeProduct(string? scannedCode, IEnumerable<ProductRecord> products)
    {
        if (!IsVariableWeightScaleBarcode(scannedCode))
            return null;

        var code = scannedCode!.Trim();
        // Layouts comuns em balanças Toledo Prix / Filizola / Urano:
        // 2 + CCCC (4 dígitos) + ... | 2 + CCCCC (5 dígitos) + ... | 2 + CCCCCC (6 dígitos) + ...
        var candidatePlus = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            TrimLeadingZeros(code.Substring(1, 4)),
            TrimLeadingZeros(code.Substring(1, 5)),
            TrimLeadingZeros(code.Substring(1, 6))
        };
        candidatePlus.Remove(string.Empty);

        if (candidatePlus.Count == 0)
            return null;

        return products.FirstOrDefault(product =>
            product.IsSoldByWeight &&
            IsShortNumericPlu(product.Code) &&
            candidatePlus.Contains(TrimLeadingZeros(product.Code)));
    }

    public static bool IsVariableWeightScaleBarcode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return false;

        var trimmed = code.Trim();
        return trimmed.Length == 13 &&
               trimmed[0] == '2' &&
               trimmed.All(char.IsDigit);
    }

    private static bool IsShortNumericPlu(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return false;

        var trimmed = code.Trim();
        return trimmed.Length is >= 1 and <= 6 && trimmed.All(char.IsDigit);
    }

    private static string TrimLeadingZeros(string value) =>
        value.Trim().TrimStart('0');

    private static async Task<BarcodeProductSuggestion?> QueryOpenFactsAsync(
        string baseUrl,
        string sourceName,
        string defaultCategory,
        string code,
        CancellationToken cancellationToken)
    {
        var url = $"{baseUrl}/api/v2/product/{Uri.EscapeDataString(code)}.json?fields=product_name,product_name_pt,generic_name_pt,generic_name,brands,quantity,categories,categories_tags";
        try
        {
            using var response = await SharedHttpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = doc.RootElement;

            if (root.TryGetProperty("status", out var statusElement))
            {
                var isFound = statusElement.ValueKind switch
                {
                    JsonValueKind.Number => statusElement.TryGetInt32(out var n) && n == 1,
                    JsonValueKind.String => statusElement.GetString() is "1" or "product_found",
                    _ => false
                };
                if (!isFound)
                    return null;
            }

            if (!root.TryGetProperty("product", out var product) || product.ValueKind != JsonValueKind.Object)
                return null;

            var rawName = FirstNonEmpty(
                GetJsonString(product, "product_name_pt"),
                GetJsonString(product, "product_name"),
                GetJsonString(product, "generic_name_pt"),
                GetJsonString(product, "generic_name"));

            if (string.IsNullOrWhiteSpace(rawName))
                return null;

            var brands = GetJsonString(product, "brands");
            var quantity = GetJsonString(product, "quantity");
            var categoriesText = GetJsonString(product, "categories");
            var tagsText = JoinJsonStringArray(product, "categories_tags");

            var formattedName = FormatProductName(rawName, brands, quantity);
            if (string.IsNullOrWhiteSpace(formattedName))
                return null;

            var category = InferCategory(formattedName, $"{categoriesText} {tagsText}", defaultCategory);
            return new BarcodeProductSuggestion(code, formattedName, category, ProductUnits.Unit, sourceName);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<BarcodeProductSuggestion?> QueryUpcItemDbAsync(
        string code,
        CancellationToken cancellationToken)
    {
        if (!code.All(char.IsDigit) || code.Length is < 8 or > 14)
            return null;

        var url = $"https://api.upcitemdb.com/prod/trial/lookup?upc={Uri.EscapeDataString(code)}";
        try
        {
            using var response = await SharedHttpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = doc.RootElement;

            if (!root.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Array ||
                items.GetArrayLength() == 0)
            {
                return null;
            }

            var first = items[0];
            var title = GetJsonString(first, "title");
            if (string.IsNullOrWhiteSpace(title))
                return null;

            var brand = GetJsonString(first, "brand");
            var size = GetJsonString(first, "size");
            var rawCategory = GetJsonString(first, "category");

            var formattedName = FormatProductName(title, brand, size);
            if (string.IsNullOrWhiteSpace(formattedName))
                return null;

            var category = InferCategory(formattedName, rawCategory ?? string.Empty, "Geral");
            return new BarcodeProductSuggestion(code, formattedName, category, ProductUnits.Unit, "UPCitemdb");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatProductName(string rawName, string? rawBrands, string? rawQuantity)
    {
        var name = NormalizeSpaces(rawName);
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        // Se o nome vier todo em MAIÚSCULAS da base, deixa com iniciais legíveis.
        if (name.Length > 4 && name.Any(char.IsLetter) && name.Where(char.IsLetter).All(char.IsUpper))
        {
            var ptBr = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");
            name = ptBr.TextInfo.ToTitleCase(name.ToLower(ptBr));
        }

        var firstBrand = rawBrands?
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(firstBrand) &&
            firstBrand.Length <= 32 &&
            !ContainsNormalized(name, firstBrand))
        {
            name = $"{name} {NormalizeSpaces(firstBrand)}";
        }

        var quantity = NormalizeSpaces(rawQuantity);
        if (!string.IsNullOrWhiteSpace(quantity) &&
            quantity.Length <= 16 &&
            !ContainsCompact(name, quantity))
        {
            name = $"{name} {quantity}";
        }

        return name.Length <= 120 ? name : name[..120].TrimEnd();
    }

    private static string InferCategory(string productName, string rawCategories, string fallbackCategory)
    {
        var combined = CommerceService.CustomerKey($"{productName} {rawCategories}");

        if (ContainsAny(combined, "REFRIGERANTE", "CERVEJA", "SUCO", "BEBIDA", "BEVERAGE", "SODA", "DRINK", "AGUA MINERAL", "VINHO", "ENERGETICO", "ISOTONICO", "CHA "))
            return "Bebidas";

        if (ContainsAny(combined, "QUEIJO", "PRESUNTO", "MORTADELA", "SALAME", "PEITO DE PERU", "APRESUNTADO", "MUSSARELA", "MOCARELA", "REQUEIJAO", "IOGURTE", "LEITE", "MANTEIGA", "MARGARINA", "LATICINIO", "DAIRIES", "CHEESE", "FRIOS"))
            return "Frios e Laticínios";

        if (ContainsAny(combined, "CARNE", "FRANGO", "LINGUICA", "SALSICHA", "HAMBURGUER", "EMPANADO", "CONGELAD", "FROZEN", "ACOUGUE"))
            return "Carnes e Congelados";

        if (ContainsAny(combined, "BISCOITO", "BOLACHA", "CHOCOLATE", "BOMBOM", "BALA ", "CHICLETE", "PIRULITO", "SALGADINHO", "SNACK", "SORVETE", "DOCE", "ACHOCOLATADO"))
            return "Doces e Snacks";

        if (ContainsAny(combined, "PAO ", "BOLO ", "TORRADA", "PADARIA", "PANIFIC"))
            return "Padaria";

        if (ContainsAny(combined, "SHAMPOO", "CONDICIONADOR", "SABONETE", "DESODORANTE", "CREME DENTAL", "ESCOVA DENTAL", "PAPEL HIGIENICO", "FRALDA", "ABSORVENTE", "HIGIENE", "COSMETIC", "BEAUTY"))
            return "Higiene e Beleza";

        if (ContainsAny(combined, "DETERGENTE", "SABAO", "AMACIANTE", "AGUA SANITARIA", "DESINFETANTE", "MULTIUSO", "ESPONJA", "SACO DE LIXO", "LIMPEZA", "CLEANING"))
            return "Limpeza";

        if (ContainsAny(combined, "RACAO", "PETISCO", "PET FOOD", "GATO", "CACHORRO"))
            return "Pet";

        if (ContainsAny(combined, "ARROZ", "FEIJAO", "MACARRAO", "OLEO", "AZEITE", "ACUCAR", "CAFE", "FARINHA", "MOLHO", "TEMPERO", "MAIONESE", "KETCHUP", "MOSTARDA", "CONSERVA", "ATUM", "SARDINHA", "MILHO", "ERVILHA"))
            return "Mercearia";

        return fallbackCategory;
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (haystack.Contains(needle, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool ContainsNormalized(string text, string part)
    {
        var normalizedText = OnlyAlphanumeric(CommerceService.CustomerKey(text));
        var normalizedPart = OnlyAlphanumeric(CommerceService.CustomerKey(part));
        return !string.IsNullOrEmpty(normalizedPart) &&
               normalizedText.Contains(normalizedPart, StringComparison.Ordinal);
    }

    private static bool ContainsCompact(string text, string part) =>
        ContainsNormalized(text, part);

    private static string OnlyAlphanumeric(string value) =>
        new(value.Where(char.IsLetterOrDigit).ToArray());

    private static string NormalizeSpaces(string? value) =>
        string.Join(' ', (value ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string? FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static string? GetJsonString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
            return null;

        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }

    private static string JoinJsonStringArray(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.Array)
            return string.Empty;

        var items = new List<string>();
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
                items.Add(text);
        }
        return string.Join(' ', items);
    }
}
