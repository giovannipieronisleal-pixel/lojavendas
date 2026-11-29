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
            defaultCategory: "Mercearia e Alimentos em Geral",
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
            QueryOpenFactsAsync("https://world.openbeautyfacts.org", "Open Beauty Facts", "Higiene, Beleza e Cosméticos", code, linkedCts.Token),
            QueryOpenFactsAsync("https://world.openproductsfacts.org", "Open Products Facts", "Utilidades Domésticas e Bazar", code, linkedCts.Token),
            QueryOpenFactsAsync("https://world.openpetfoodfacts.org", "Open Pet Food Facts", "Pet Shop e Rações", code, linkedCts.Token)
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

            var category = InferCategory(formattedName, rawCategory ?? string.Empty, "Outros / Geral");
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
        var combined = CommerceService.CustomerKey($" {productName} {rawCategories} ");

        if (ContainsAny(combined, "SUPER BONDER", "TEKBOND", "TEK BOND", "COLA INSTANTANEA", "COLA QUENTE", "COLA BRANCA", "COLA BASTAO", "COLA DE CONTATO", "COLA DE MADEIRA", "COLA SILICONE", "COLA TUDO", "ADESIVO INSTANTANEO", "ARALDITE", "DUREPOXI", "EPOXI", "FITA ADESIVA", "FITA DUPLA FACE", "FITA CREPE", "FITA EMPACOTAMENTO", "DUREX", "GLUE", "ADHESIVE"))
            return "Colas, Fitas e Adesivos";

        if (ContainsAny(combined, "FERRAMENTA", "MARTELO", "ALICATE", "CHAVE DE FENDA", "CHAVE PHILLIPS", "CHAVE INGLESA", "PARAFUSO", "BUCHA", "PREGO", "TRENA", "SERROTE", "BROCA", "LIXA ", "CADEADO", "DOBRADICA", "FERRAGEM", "CONSTRUCAO", "HARDWARE", "HAND TOOL", "POWER TOOL", "SCREWDRIVER", "WRENCH", "PLIERS", "SILICONE", "VEDACAO"))
            return "Ferramentas e Construção";

        if (ContainsAny(combined, "LAMPADA", "DISJUNTOR", "TOMADA", "INTERRUPTOR", "EXTENSAO ELETRICA", "FILTRO DE LINHA", "FITA ISOLANTE", "BENJAMIN", "ADAPTADOR DE TOMADA", "PILHA", "BATERIA ALCALINA", "LANTERNA", "ELETRIC", "LIGHTING", "LIGHT BULB"))
            return "Elétrica e Iluminação";

        if (ContainsAny(combined, "TORNEIRA", "CHUVEIRO", "REGISTRO", "SIFAO", "ENGATE", "MANGUEIRA", "FITA VEDA ROSCA", "CANO PVC", "CONEXAO PVC", "HIDRAULIC", "PLUMBING", "JARDIM", "JARDINAGEM", "VASO DE PLANTA", "TERRA VEGETAL", "ADUBO", "SEMENTE", "GARDEN"))
            return "Hidráulica e Jardim";

        if (ContainsAny(combined, "BRINQUEDO", "BONECA", "CARRINHO", "BOLA ", "QUEBRA CABECA", "JOGO DE TABULEIRO", "BARALHO", "MASSINHA", "SLIME", "PIAO", "LEGO", "PELUCIA", "NERF", "TOY", "GAMES", "PUZZLE", "DOLL", "ACTION FIGURE"))
            return "Brinquedos e Jogos";

        if (ContainsAny(combined, "CADERNO", "CANETA", "CANETINHA", "LAPIS", "LAPISEIRA", "GRAFITE", "BORRACHA", "APONTADOR", "MARCA TEXTO", "CORRETIVO", "GIZ DE CERA", "REGUA", "CARTOLINA", "PAPEL SULFITE", "CHAMEX", "BLOCO DE NOTAS", "ENVELOPE", "PASTA ESCOLAR", "GRAMPEADOR", "GRAMPO", "CLIPS", "TESOURA ESCOLAR", "FABER CASTELL", "TILIBRA", "PAPELARIA", "ESCRITORIO", "MATERIAL ESCOLAR", "OFFICE SUPPLIES", "STATIONERY"))
            return "Papelaria e Escritório";

        if (ContainsAny(combined, "CABO USB", "CABO DE CELULAR", "CABO TIPO C", "TYPE C", "LIGHTNING", "MICRO USB", "CARREGADOR", "FONTE USB", "POWER BANK", "FONE DE OUVIDO", "HEADPHONE", "EARBUD", "AIRPOD", "TWS", "CAIXA DE SOM", "MOUSE", "TECLADO", "PEN DRIVE", "CARTAO DE MEMORIA", "CAPINHA", "PELICULA", "SUPORTE VEICULAR", "CONTROLE REMOTO", "CALCULADORA", "ELETRONIC", "INFORMATICA", "COMPUTER", "ELECTRONICS", "CELL PHONE"))
            return "Eletrônicos e Celulares";

        if (ContainsAny(combined, "OLEO LUBRIFICANTE", "FLUIDO DE FREIO", "ADITIVO RADIADOR", "LIMPA PNEU", "PRETINHO", "SHAMPOO AUTOMOTIVO", "CERA AUTOMOTIVA", "AROMATIZANTE VEICULAR", "PALHETA", "AUTOMOTIV", "MOTOR OIL", "CAR CARE"))
            return "Automotivo";

        if (ContainsAny(combined, "BALAO", "BEXIGA", "VELA DE ANIVERSARIO", "EMBRULHO", "SACOLA DE PRESENTE", "DECORACAO DE FESTA", "CONFITE", "PARTY", "GIFT"))
            return "Festas e Presentes";

        if (ContainsAny(combined, "CHINELO", "SANDALIA", "TENIS ", "SAPATO", "MEIA ", "BONE ", "CHAPEU", "CINTO ", "CARTEIRA", "BOLSA ", "MOCHILA", "CUECA", "CALCINHA", "SUTIA", "CAMISETA", "CAMISA", "BERMUDA", "SHORT ", "CALCA ", "VESTIDO", "BLUSA", "JAQUETA", "MOLETOM", "PIJAMA", "ROUPA", "GUARDA CHUVA", "CAPA DE CHUVA", "VESTUARIO", "CALCADO", "APPAREL", "CLOTHING", "FOOTWEAR", "SHIRT", "PANTS", "DRESS"))
            return "Roupas, Calçados e Acessórios";

        if (ContainsAny(combined, "TOALHA", "PANO DE PRATO", "PANO DE CHAO", "TAPETE", "LENCOL", "TRAVESSEIRO", "COBERTOR", "CAMA MESA"))
            return "Cama, Mesa e Banho";

        if (ContainsAny(combined, "ANZOL", "LINHA DE PESCA", "ISCA", "MOLINETE", "PESCA", "CAMPING", "GARRAFA SQUEEZE", "ESPORTE", "SPORTING"))
            return "Esporte, Pesca e Lazer";

        if (ContainsAny(combined, "COPO DESCARTAVEL", "PRATO DESCARTAVEL", "TALHER DESCARTAVEL", "GUARDANAPO", "PAPEL ALUMINIO", "FILME PVC", "PAPEL TOALHA", "SACO DE LIXO", "SACOLA PLASTICA", "MARMITEX", "EMBALAGEM", "CANUDO", "PALITO DE DENTE"))
            return "Descartáveis e Embalagens";

        if (ContainsAny(combined, "PANELA", "FRIGIDEIRA", "POTE ", "VASILHA", "JARRA", "GARRAFA TERMICA", "TALHER", "FACA DE COZINHA", "COLHER", "GARFO", "ASSADEIRA", "ISQUEIRO", "FOSFORO", "VELA ", "PRENDEDOR DE ROUPA", "VARAL", "VASSOURA", "RODO ", "BALDE", "BACIA", "UTILIDADE", "BAZAR", "KITCHENWARE", "HOME & KITCHEN"))
            return "Utilidades Domésticas e Bazar";

        if (ContainsAny(combined, "FRALDA", "LENCO UMEDECIDO", "MAMADEIRA", "CHUPETA", "INFANTIL", "BEBE ", "BABY"))
            return "Bebê e Infantil";

        if (ContainsAny(combined, "CURATIVO", "BAND AID", "ALGODAO", "GAZE", "SORO FISIOLOGICO", "ALCOOL 70", "TERMOMETRO", "PRESERVATIVO", "VITAMina", "VITAMINA", "SUPLEMENTO", "HEALTH", "PHARMACY"))
            return "Saúde e Farmácia";

        if (ContainsAny(combined, "CARVAO", "ACENDEDOR", "CIGARRO", "TABACARIA", "NARGUILE", "SEDA "))
            return "Conveniência e Tabacaria";

        if (ContainsAny(combined, "CERVEJA", "CHOPP", "CHOP ", "VINHO", "WHISKY", "VODKA", "CACHACA", "PINGA", "AGUARDENTE", "COROTE", "CONHAQUE", "CAMPARI", "APERITIVO", "GIN ", "ESPUMANTE", "LICOR", "CATUABA", "BEBIDA MISTA", "SMIRNOFF", "SKOL", "BRAHMA", "HEINEKEN", "ANTARCTICA", "ITAIPAVA", "AMSTEL", "BUDWEISER", "SPATEN", "CORONA", "51 ", "YPIOCA", "VELHO BARREIRO", "PITÚ", "PITU ", "BEBIDA ALCOOLICA", "ALCOHOLIC", "BEER", "WINE", "SPIRITS"))
            return "Cervejas e Bebidas Alcoólicas";

        if (ContainsAny(combined, "REFRIGERANTE", "SUCO", "BEBIDA", "BEVERAGE", "SODA", "DRINK", "AGUA MINERAL", "AGUA COM GAS", "AGUA DE COCO", "ENERGETICO", "ISOTONICO", "CHA "))
            return "Bebidas";

        if (ContainsAny(combined, "QUEIJO", "PRESUNTO", "MORTADELA", "SALAME", "PEITO DE PERU", "APRESUNTADO", "MUSSARELA", "MOCARELA", "REQUEIJAO", "IOGURTE", "LEITE", "MANTEIGA", "MARGARINA", "CREME DE LEITE", "LEITE CONDENSADO", "LATICINIO", "DAIRIES", "CHEESE", "FRIOS"))
            return "Frios e Laticínios";

        if (ContainsAny(combined, "CARNE", "FRANGO", "PEIXE", "LINGUICA", "SALSICHA", "BACON", "HAMBURGUER", "EMPANADO", "LASANHA CONGELADA", "PAO DE QUEIJO CONGELADO", "CONGELAD", "FROZEN", "ACOUGUE"))
            return "Açougue e Congelados";

        if (ContainsAny(combined, "FRUTA", "VERDURA", "LEGUME", "HORTIFRUTI", "BANANA", "MACA ", "TOMATE", "CEBOLA", "BATATA", "ALHO ", "OVOS", "OVO "))
            return "Hortifruti";

        if (ContainsAny(combined, "BISCOITO", "BOLACHA", "WAFER", "CREAM CRACKER", "AGUA E SAL", "MAIZENA", "ROSQUINHA", "COOKIE", "POLVILHO", "SALGADINHO", "CHIPS", "BATATA PALHA", "AMENDOIM", "PIPOCA", "CHOCOLATE", "BOMBOM", "TRUF", "BALA ", "CHICLETE", "PIRULITO", "GOMA ", "SNACK", "SORVETE", "PICOL", "DOCE", "PAÇOCA", "PACOCA", "GELATINA", "BISCUIT", "CRACKER", "CANDY"))
            return "Biscoitos, Doces e Snacks";

        if (ContainsAny(combined, "PAO ", "BOLO ", "TORRADA", "CEREAL", "AVEIA", "GRANOLA", "ACHOCOLATADO", "GELEIA", "PADARIA", "PANIFIC"))
            return "Padaria e Matinais";

        if (ContainsAny(combined, "MOLHO", "TEMPERO", "CALDO ", "MAIONESE", "KETCHUP", "MOSTARDA", "VINAGRE", "AZEITE", "PIMENTA", "OREGANO", "SAL ", "SAUCE", "CONDIMENT", "SPICE"))
            return "Temperos e Molhos";

        if (ContainsAny(combined, "PERFUME", "EAU DE PARFUM", "EAU DE TOILETTE", "PARFUM", "DEO COLONIA", "COLONIA", "BODY SPLASH", "BODY MIST", "FRAGRANCIA", "FRAGRANCE", "IMPORTADO", "PERFUME IMPORTADO", "COLOGNE"))
            return "Perfumes e Importados";

        if (ContainsAny(combined, "SHAMPOO", "CONDICIONADOR", "CREME PARA PENTEAR", "MASCARA CAPILAR", "TINTURA", "COLORACAO", "GEL FIXADOR", "POMADA CAPILAR", "SABONETE", "DESODORANTE", "MAQUIAGEM", "BATOM", "RIMEL", "MASCARA DE CILIOS", "BASE LIQUIDA", "PO COMPACTO", "CREME DENTAL", "ESCOVA DENTAL", "ENXAGUANTE", "FIO DENTAL", "PAPEL HIGIENICO", "ABSORVENTE", "APARELHO DE BARBEAR", "HIDRATANTE", "LOCAO", "PROTETOR SOLAR", "ESMALTE", "ACETONA", "REMOVEDOR", "ALICATE DE UNHA", "PINCA", "BELEZA", "HIGIENE", "PERFUMARIA", "COSMETIC", "BEAUTY", "MAKEUP", "HAIR CARE", "SKIN CARE"))
            return "Higiene, Beleza e Cosméticos";

        if (ContainsAny(combined, "DETERGENTE", "SABAO", "LAVA ROUPAS", "AMACIANTE", "AGUA SANITARIA", "ALVEJANTE", "DESINFETANTE", "MULTIUSO", "LIMPA VIDRO", "DESENGORDURANTE", "LUSTRA MOVEIS", "ESPONJA DE ACO", "ESPONJA", "INSETICIDA", "LIMPEZA", "CLEANING"))
            return "Limpeza";

        if (ContainsAny(combined, "RACAO", "PETISCO", "AREIA HIGIENICA", "COLEIRA", "PET FOOD", "GATO", "CACHORRO", "PASSARO"))
            return "Pet Shop e Rações";

        if (ContainsAny(combined, "ARROZ", "FEIJAO", "MACARRAO", "MIOJO", "SOPA ", "MASSA ", "OLEO DE SOJA", "ACUCAR", "ADOCANTE", "CAFE", "CAPPUCCINO", "FARINHA", "FUBA", "AMIDO DE MILHO", "POLVILHO", "FERMENTO", "TAPIOCA", "LEITE DE COCO", "COCO RALADO", "CONSERVA", "ATUM", "SARDINHA", "MILHO", "ERVILHA", "LENTILHA", "AZEITONA", "PALMITO", "GOIABADA", "DOCE DE LEITE", "MEL ", "FEIJOADA", "ALIMENTO", "FOOD"))
            return "Mercearia e Alimentos em Geral";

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
