using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using lojavendas.Models;

namespace lojavendas.Services;

/// <summary>
/// Exporta e importa o catálogo de produtos em formato de planilha do Excel (.xlsx) e também CSV (.csv).
/// </summary>
public static class ProductSpreadsheetService
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    private static readonly XNamespace MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace ContentTypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";

    /// <summary>
    /// Gera um arquivo .xlsx compatível com Microsoft Excel, Google Planilhas e LibreOffice Calc.
    /// </summary>
    public static void WriteXlsx(string filePath, IReadOnlyList<ProductRecord> products)
    {
        if (File.Exists(filePath))
            File.Delete(filePath);

        using var stream = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);

        WriteXmlEntry(archive, "[Content_Types].xml", new XDocument(
            new XElement(ContentTypesNs + "Types",
                new XElement(ContentTypesNs + "Default",
                    new XAttribute("Extension", "rels"),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
                new XElement(ContentTypesNs + "Default",
                    new XAttribute("Extension", "xml"),
                    new XAttribute("ContentType", "application/xml")),
                new XElement(ContentTypesNs + "Override",
                    new XAttribute("PartName", "/xl/workbook.xml"),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml")),
                new XElement(ContentTypesNs + "Override",
                    new XAttribute("PartName", "/xl/worksheets/sheet1.xml"),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")))));

        WriteXmlEntry(archive, "_rels/.rels", new XDocument(
            new XElement(PkgRelNs + "Relationships",
                new XElement(PkgRelNs + "Relationship",
                    new XAttribute("Id", "rId1"),
                    new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"),
                    new XAttribute("Target", "xl/workbook.xml")))));

        WriteXmlEntry(archive, "xl/workbook.xml", new XDocument(
            new XElement(MainNs + "workbook",
                new XAttribute(XNamespace.Xmlns + "r", RelNs),
                new XElement(MainNs + "sheets",
                    new XElement(MainNs + "sheet",
                        new XAttribute("name", "Produtos"),
                        new XAttribute("sheetId", "1"),
                        new XAttribute(RelNs + "id", "rId1"))))));

        WriteXmlEntry(archive, "xl/_rels/workbook.xml.rels", new XDocument(
            new XElement(PkgRelNs + "Relationships",
                new XElement(PkgRelNs + "Relationship",
                    new XAttribute("Id", "rId1"),
                    new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"),
                    new XAttribute("Target", "worksheets/sheet1.xml")))));

        var sheetData = new XElement(MainNs + "sheetData");
        sheetData.Add(CreateRow(1,
            CreateTextCell("A1", "Nome"),
            CreateTextCell("B1", "Codigo"),
            CreateTextCell("C1", "Categoria"),
            CreateTextCell("D1", "Preco"),
            CreateTextCell("E1", "Estoque"),
            CreateTextCell("F1", "Unidade")));

        for (var i = 0; i < products.Count; i++)
        {
            var rowNumber = i + 2;
            var product = products[i];
            sheetData.Add(CreateRow(rowNumber,
                CreateTextCell($"A{rowNumber}", product.Name),
                CreateTextCell($"B{rowNumber}", product.Code),
                CreateTextCell($"C{rowNumber}", product.Category),
                CreateNumberCell($"D{rowNumber}", product.Price.ToString("0.00", CultureInfo.InvariantCulture)),
                CreateNumberCell($"E{rowNumber}", product.StockQuantity.ToString("0.###", CultureInfo.InvariantCulture)),
                CreateTextCell($"F{rowNumber}", ProductUnits.Normalize(product.SaleUnit))));
        }

        WriteXmlEntry(archive, "xl/worksheets/sheet1.xml", new XDocument(
            new XElement(MainNs + "worksheet", sheetData)));
    }

    /// <summary>
    /// Lê uma planilha (.xlsx ou .csv) e retorna a lista de produtos encontrados.
    /// </summary>
    public static IReadOnlyList<ProductInput> ReadProducts(Stream stream, string fileName)
    {
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        memory.Position = 0;

        var isZip = memory.Length >= 4 &&
                    memory.GetBuffer()[0] == 'P' &&
                    memory.GetBuffer()[1] == 'K';
        var extension = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();

        var rows = isZip || extension == ".xlsx"
            ? ReadXlsxRows(memory)
            : ReadCsvRows(memory);

        return ParseProductRows(rows);
    }

    private static List<string[]> ReadXlsxRows(Stream stream)
    {
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);

        var sharedStrings = new List<string>();
        var sharedStringsEntry = archive.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName.Replace('\\', '/'), "xl/sharedStrings.xml", StringComparison.OrdinalIgnoreCase));
        if (sharedStringsEntry is not null)
        {
            using var ssStream = sharedStringsEntry.Open();
            var ssDoc = XDocument.Load(ssStream);
            foreach (var si in ssDoc.Descendants().Where(e => e.Name.LocalName == "si"))
            {
                var text = string.Concat(si.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value));
                sharedStrings.Add(text);
            }
        }

        var sheetEntry = archive.Entries
            .Where(e => e.FullName.Replace('\\', '/').StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase) &&
                        e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("Não foi encontrada nenhuma aba na planilha Excel.");

        using var sheetStream = sheetEntry.Open();
        var sheetDoc = XDocument.Load(sheetStream);
        var result = new List<string[]>();

        foreach (var rowElement in sheetDoc.Descendants().Where(e => e.Name.LocalName == "row"))
        {
            var cells = new List<string>();
            foreach (var cell in rowElement.Elements().Where(e => e.Name.LocalName == "c"))
            {
                var cellRef = cell.Attribute("r")?.Value;
                var colIndex = GetColumnIndex(cellRef, cells.Count);
                while (cells.Count <= colIndex)
                    cells.Add(string.Empty);

                var type = cell.Attribute("t")?.Value;
                string value;
                if (type == "s")
                {
                    var indexText = cell.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value;
                    value = int.TryParse(indexText, out var ssIndex) && ssIndex >= 0 && ssIndex < sharedStrings.Count
                        ? sharedStrings[ssIndex]
                        : string.Empty;
                }
                else if (type == "inlineStr")
                {
                    value = string.Concat(cell.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value));
                }
                else
                {
                    value = cell.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? string.Empty;
                }

                cells[colIndex] = value.Trim();
            }

            if (cells.Any(c => !string.IsNullOrWhiteSpace(c)))
                result.Add(cells.ToArray());
        }

        return result;
    }

    private static int GetColumnIndex(string? cellReference, int fallbackIndex)
    {
        if (string.IsNullOrWhiteSpace(cellReference))
            return fallbackIndex;

        var col = 0;
        var hasLetters = false;
        foreach (var ch in cellReference)
        {
            if (char.IsLetter(ch))
            {
                hasLetters = true;
                col = (col * 26) + (char.ToUpperInvariant(ch) - 'A' + 1);
            }
            else
            {
                break;
            }
        }

        return hasLetters ? col - 1 : fallbackIndex;
    }

    private static List<string[]> ReadCsvRows(MemoryStream stream)
    {
        stream.Position = 0;
        var bytes = stream.ToArray();
        var content = DecodeText(bytes);
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var nonEmptyLines = lines.Where(line => !string.IsNullOrWhiteSpace(line)).ToList();
        if (nonEmptyLines.Count == 0)
            return [];

        var firstLine = nonEmptyLines[0];
        var separator = DetectSeparator(firstLine);

        return nonEmptyLines
            .Select(line => SplitCsvLine(line, separator))
            .Where(cols => cols.Any(c => !string.IsNullOrWhiteSpace(c)))
            .ToList();
    }

    private static string DecodeText(byte[] bytes)
    {
        var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        try
        {
            return utf8Strict.GetString(bytes).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    private static char DetectSeparator(string sampleLine)
    {
        char[] candidates = [';', ',', '\t'];
        return candidates
            .OrderByDescending(sep => sampleLine.Count(ch => ch == sep))
            .First();
    }

    private static string[] SplitCsvLine(string line, char separator)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (ch == separator && !inQuotes)
            {
                fields.Add(current.ToString().Trim());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        fields.Add(current.ToString().Trim());
        return fields.ToArray();
    }

    private static IReadOnlyList<ProductInput> ParseProductRows(List<string[]> rows)
    {
        if (rows.Count == 0)
            return [];

        var nameCol = 0;
        var codeCol = 1;
        var categoryCol = 2;
        var priceCol = 3;
        var stockCol = 4;
        var unitCol = 5;
        var startRow = 0;

        if (IsHeaderRow(rows[0], out var mappedCols))
        {
            (nameCol, codeCol, categoryCol, priceCol, stockCol, unitCol) = mappedCols;
            startRow = 1;
        }

        var products = new List<ProductInput>();
        for (var r = startRow; r < rows.Count; r++)
        {
            var row = rows[r];
            var name = GetCell(row, nameCol);
            var code = GetCell(row, codeCol);
            var category = GetCell(row, categoryCol);
            var priceText = GetCell(row, priceCol);
            var stockText = GetCell(row, stockCol);
            var unitText = GetCell(row, unitCol);

            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(code))
                continue;

            if (string.IsNullOrWhiteSpace(category))
                category = "Geral";

            var cleanedPriceText = priceText.Replace("/kg", string.Empty, StringComparison.OrdinalIgnoreCase);
            if (!MoneyParser.TryParse(cleanedPriceText, out var price) || price <= 0)
                throw new ArgumentException($"Linha {r + 1}: preço inválido para o item \"{(string.IsNullOrWhiteSpace(name) ? code : name)}\".");

            var hasKgHint = unitText.Contains("kg", StringComparison.OrdinalIgnoreCase) ||
                            unitText.Contains("quilo", StringComparison.OrdinalIgnoreCase) ||
                            unitText.Contains("peso", StringComparison.OrdinalIgnoreCase) ||
                            stockText.Contains("kg", StringComparison.OrdinalIgnoreCase) ||
                            priceText.Contains("/kg", StringComparison.OrdinalIgnoreCase);

            var cleanedStockText = stockText
                .Replace("kg", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Replace("un.", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Replace("un", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Trim();

            var stock = string.IsNullOrWhiteSpace(cleanedStockText) ? 0m : -1m;
            if (!string.IsNullOrWhiteSpace(cleanedStockText) &&
                (!MoneyParser.TryParse(cleanedStockText, out stock) || stock < 0))
            {
                throw new ArgumentException($"Linha {r + 1}: estoque inválido para o item \"{(string.IsNullOrWhiteSpace(name) ? code : name)}\".");
            }

            var isKg = hasKgHint || (string.IsNullOrWhiteSpace(unitText) && stock % 1m != 0m);
            stock = isKg
                ? decimal.Round(stock, 3, MidpointRounding.AwayFromZero)
                : decimal.Round(stock, 0, MidpointRounding.AwayFromZero);

            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException($"Linha {r + 1}: informe o nome do produto.");
            if (string.IsNullOrWhiteSpace(code))
                throw new ArgumentException($"Linha {r + 1}: informe o código do produto \"{name}\".");

            products.Add(new ProductInput
            {
                Name = name.Trim(),
                Code = code.Trim(),
                Category = category.Trim(),
                SaleUnit = isKg ? ProductUnits.Kilogram : ProductUnits.Unit,
                Price = price,
                Stock = stock
            });
        }

        return products;
    }

    private static bool IsHeaderRow(string[] firstRow, out (int Name, int Code, int Category, int Price, int Stock, int Unit) columns)
    {
        var normalized = firstRow.Select(CommerceService.CustomerKey).ToArray();
        var nameIdx = Array.FindIndex(normalized, c => c.Contains("NOME") || c.Contains("PRODUTO") || c.Contains("ITEM") || c.Contains("DESCRICAO"));
        var codeIdx = Array.FindIndex(normalized, c => c.Contains("COD") || c.Contains("SKU") || c.Contains("BARRA"));
        var catIdx = Array.FindIndex(normalized, c => c.Contains("CAT") || c.Contains("SETOR") || c.Contains("GRUPO"));
        var priceIdx = Array.FindIndex(normalized, c => c.Contains("PRECO") || c.Contains("VALOR"));
        var stockIdx = Array.FindIndex(normalized, c => c.Contains("ESTOQ") || c.Contains("QTD") || c.Contains("QUANT"));
        var unitIdx = Array.FindIndex(normalized, c => c.Contains("UNID") || c.Contains("MEDIDA") || c.Contains("TIPO"));

        if (nameIdx >= 0 || codeIdx >= 0 || priceIdx >= 0)
        {
            columns = (
                nameIdx >= 0 ? nameIdx : 0,
                codeIdx >= 0 ? codeIdx : 1,
                catIdx >= 0 ? catIdx : 2,
                priceIdx >= 0 ? priceIdx : 3,
                stockIdx >= 0 ? stockIdx : 4,
                unitIdx >= 0 ? unitIdx : 5);
            return true;
        }

        columns = (0, 1, 2, 3, 4, 5);
        return false;
    }

    private static string GetCell(string[] row, int index) =>
        index >= 0 && index < row.Length ? row[index].Trim() : string.Empty;

    private static XElement CreateRow(int rowNumber, params XElement[] cells) =>
        new(MainNs + "row", new XAttribute("r", rowNumber), cells);

    private static XElement CreateTextCell(string reference, string value) =>
        new(MainNs + "c",
            new XAttribute("r", reference),
            new XAttribute("t", "inlineStr"),
            new XElement(MainNs + "is",
                new XElement(MainNs + "t", value ?? string.Empty)));

    private static XElement CreateNumberCell(string reference, string numericInvariant) =>
        new(MainNs + "c",
            new XAttribute("r", reference),
            new XElement(MainNs + "v", numericInvariant));

    private static void WriteXmlEntry(ZipArchive archive, string entryPath, XDocument document)
    {
        var entry = archive.CreateEntry(entryPath, CompressionLevel.Fastest);
        using var entryStream = entry.Open();
        using var writer = new StreamWriter(entryStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        document.Save(writer);
    }
}
