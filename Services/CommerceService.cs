using System.Globalization;
using System.Text;
using lojavendas.Models;
using SQLite;

namespace lojavendas.Services;

public sealed class CommerceService
{
    private readonly SQLiteAsyncConnection _database;
    private readonly SemaphoreSlim _initializationLock = new(1, 1);
    private readonly SemaphoreSlim _backupLock = new(1, 1);
    private readonly string _backupDirectory;
    private bool _isInitialized;
    private int _dataVersion = 1;

    public int DataVersion => Volatile.Read(ref _dataVersion);

    private string BackupDirectory => _backupDirectory;

    public CommerceService()
        : this(
            Path.Combine(FileSystem.AppDataDirectory, "lojavendas.db3"),
            Path.Combine(FileSystem.AppDataDirectory, "Backups"))
    {
    }

    internal CommerceService(string databasePath, string backupDirectory)
    {
        _database = new SQLiteAsyncConnection(databasePath);
        _backupDirectory = backupDirectory;
    }

    public async Task<IReadOnlyList<ProductRecord>> GetProductsAsync(bool availableOnly = false)
    {
        await EnsureInitializedAsync();
        var query = _database.Table<ProductRecord>();
        if (availableOnly)
            query = query.Where(product => product.StockInGrams > 0 || product.Stock > 0);

        return await query.OrderBy(product => product.Name).ToListAsync();
    }

    public async Task CreateProductAsync(ProductInput input)
    {
        await EnsureInitializedAsync();
        ValidateProduct(input);

        var product = new ProductRecord
        {
            Name = input.Name.Trim(),
            Code = input.Code.Trim(),
            Category = input.Category.Trim(),
            SaleUnit = ProductUnits.Normalize(input.SaleUnit),
            Price = input.Price,
            StockQuantity = input.Stock
        };

        try
        {
            await _database.InsertAsync(product);
            Interlocked.Increment(ref _dataVersion);
        }
        catch (SQLiteException exception) when (exception.Result == SQLite3.Result.Constraint)
        {
            throw new InvalidOperationException("Já existe um produto com esse código.", exception);
        }
    }

    public async Task UpdateProductAsync(int productId, ProductInput input)
    {
        await EnsureInitializedAsync();
        ValidateProduct(input);

        var product = await _database.FindAsync<ProductRecord>(productId)
            ?? throw new InvalidOperationException("O produto não foi encontrado.");

        product.Name = input.Name.Trim();
        product.Code = input.Code.Trim();
        product.Category = input.Category.Trim();
        product.SaleUnit = ProductUnits.Normalize(input.SaleUnit);
        product.Price = input.Price;
        product.StockQuantity = input.Stock;

        try
        {
            await _database.UpdateAsync(product);
            Interlocked.Increment(ref _dataVersion);
        }
        catch (SQLiteException exception) when (exception.Result == SQLite3.Result.Constraint)
        {
            throw new InvalidOperationException("Já existe um produto com esse código.", exception);
        }
    }

    public async Task<ProductRecord> AddStockAsync(int productId, decimal quantity)
    {
        await EnsureInitializedAsync();
        if (quantity <= 0)
            throw new ArgumentException("A quantidade a adicionar deve ser maior que zero.");

        ProductRecord? updated = null;
        await _database.RunInTransactionAsync(connection =>
        {
            var product = connection.Find<ProductRecord>(productId)
                ?? throw new InvalidOperationException("O produto não foi encontrado.");
            if (!product.IsSoldByWeight && quantity % 1m != 0m)
                throw new ArgumentException("Produtos vendidos por unidade só aceitam quantidades inteiras.");

            product.StockQuantity = checked(product.StockQuantity + quantity);
            connection.Update(product);
            updated = product;
        });

        Interlocked.Increment(ref _dataVersion);
        return updated!;
    }

    /// <summary>
    /// Importa uma lista de produtos: cria os códigos novos e atualiza (somando ao estoque) os códigos já existentes.
    /// </summary>
    public async Task<(int Created, int Updated)> ImportProductsAsync(IReadOnlyList<ProductInput> inputs)
    {
        await EnsureInitializedAsync();
        if (inputs.Count == 0)
            throw new ArgumentException("A planilha não contém nenhum produto para importar.");

        foreach (var input in inputs)
            ValidateProduct(input);

        var created = 0;
        var updated = 0;

        await _database.RunInTransactionAsync(connection =>
        {
            var existingByCode = connection.Table<ProductRecord>()
                .ToList()
                .ToDictionary(p => p.Code.Trim(), StringComparer.OrdinalIgnoreCase);

            foreach (var input in inputs)
            {
                var code = input.Code.Trim();
                if (existingByCode.TryGetValue(code, out var existing))
                {
                    existing.Name = input.Name.Trim();
                    existing.Category = input.Category.Trim();
                    existing.SaleUnit = ProductUnits.Normalize(input.SaleUnit);
                    existing.Price = input.Price;
                    existing.StockQuantity = checked(existing.StockQuantity + input.Stock);
                    connection.Update(existing);
                    updated++;
                }
                else
                {
                    var product = new ProductRecord
                    {
                        Name = input.Name.Trim(),
                        Code = code,
                        Category = input.Category.Trim(),
                        SaleUnit = ProductUnits.Normalize(input.SaleUnit),
                        Price = input.Price,
                        StockQuantity = input.Stock
                    };
                    connection.Insert(product);
                    existingByCode[code] = product;
                    created++;
                }
            }
        });

        Interlocked.Increment(ref _dataVersion);
        return (created, updated);
    }

    /// <summary>
    /// Nomes de clientes que já tiveram vendas a prazo (grafia mais recente de cada cliente).
    /// </summary>
    public async Task<IReadOnlyList<string>> GetCreditCustomerNamesAsync()
    {
        var sales = await GetCreditSalesAsync();
        return sales
            .Where(sale => !string.IsNullOrWhiteSpace(sale.CustomerName))
            .GroupBy(sale => CustomerKey(sale.CustomerName))
            .Select(group => group.First().CustomerName)
            .OrderBy(name => name, StringComparer.Create(PtBr, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace))
            .ToList();
    }

    public async Task<IReadOnlyList<CustomerAccount>> GetCustomerAccountsAsync()
    {
        var sales = await GetCreditSalesAsync();
        var latestPaymentMethods = await GetLatestDebtPaymentMethodsAsync();
        foreach (var sale in sales)
        {
            if (latestPaymentMethods.TryGetValue(sale.Id, out var method))
                sale.LatestPaymentMethodText = method;
        }

        return sales
            .GroupBy(sale => CustomerKey(sale.CustomerName))
            .Select(group => new CustomerAccount(
                group.First().CustomerDisplay,
                group.OrderByDescending(sale => sale.CreatedAt).ToList()))
            .OrderBy(account => account.Name, StringComparer.Create(PtBr, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace))
            .ToList();
    }

    /// <summary>
    /// Registra um pagamento na conta do cliente, quitando primeiro as vendas pendentes mais antigas.
    /// </summary>
    public async Task<IReadOnlyList<SalePaymentRecord>> RegisterCustomerPaymentAsync(string customerName, decimal amount, string paymentMethod)
    {
        await EnsureInitializedAsync();
        if (amount <= 0)
            throw new ArgumentException("O valor do pagamento deve ser maior que zero.");
        if (paymentMethod is not ("Dinheiro" or "Pix" or "Cartão"))
            throw new ArgumentException("Selecione uma forma de pagamento válida.");

        var amountInCents = decimal.ToInt64(decimal.Round(amount * 100m, 0, MidpointRounding.AwayFromZero));
        if (amountInCents <= 0)
            throw new ArgumentException("O valor do pagamento deve ser de pelo menos R$ 0,01.");

        var key = CustomerKey(customerName);
        var createdPayments = new List<SalePaymentRecord>();
        await _database.RunInTransactionAsync(connection =>
        {
            var pendingSales = connection.Table<SaleRecord>()
                .Where(sale => sale.PaymentMethod == "Pagar depois" && sale.Status == "Pendente")
                .ToList()
                .Where(sale => CustomerKey(sale.CustomerName) == key)
                .OrderBy(sale => sale.CreatedAt)
                .ThenBy(sale => sale.Id)
                .ToList();

            var outstandingInCents = pendingSales.Sum(sale => sale.TotalInCents - sale.AmountPaidInCents);
            if (outstandingInCents <= 0)
                throw new InvalidOperationException("Este cliente não possui saldo devedor.");
            if (amountInCents > outstandingInCents)
                throw new ArgumentException("O pagamento não pode ser maior que o saldo devedor do cliente.");

            var remainingPayment = amountInCents;
            var now = DateTime.Now;
            foreach (var sale in pendingSales)
            {
                if (remainingPayment <= 0)
                    break;

                var saleOutstanding = sale.TotalInCents - sale.AmountPaidInCents;
                if (saleOutstanding <= 0)
                    continue;

                var applied = Math.Min(saleOutstanding, remainingPayment);
                remainingPayment -= applied;

                var totalPaidInCents = sale.AmountPaidInCents + applied;
                var payment = new SalePaymentRecord
                {
                    SaleId = sale.Id,
                    PaymentMethod = paymentMethod,
                    AmountInCents = applied,
                    TotalPaidInCents = totalPaidInCents,
                    OutstandingAfterInCents = sale.TotalInCents - totalPaidInCents,
                    SaleTotalInCents = sale.TotalInCents,
                    CreatedAt = now
                };
                connection.Insert(payment);
                payment.ReceiptNumber = $"PG-{payment.Id:0000}";
                connection.Update(payment);
                createdPayments.Add(payment);

                sale.AmountPaidInCents = totalPaidInCents;
                if (sale.AmountPaidInCents >= sale.TotalInCents)
                    sale.Status = "Concluída";
                connection.Update(sale);
            }
        });

        Interlocked.Increment(ref _dataVersion);
        return createdPayments;
    }

    public async Task<IReadOnlyList<SaleRecord>> GetSalesAsync(bool debtsOnly = false)
    {
        await EnsureInitializedAsync();
        var query = _database.Table<SaleRecord>();
        if (debtsOnly)
            query = query.Where(sale => sale.Status == "Pendente");

        return await query.OrderByDescending(sale => sale.CreatedAt).ToListAsync();
    }

    public async Task<IReadOnlyList<SaleRecord>> GetCreditSalesAsync()
    {
        await EnsureInitializedAsync();
        return await _database.Table<SaleRecord>()
            .Where(sale => sale.PaymentMethod == "Pagar depois")
            .OrderByDescending(sale => sale.CreatedAt)
            .ToListAsync();
    }

    public async Task<IReadOnlyDictionary<int, string>> GetLatestDebtPaymentMethodsAsync()
    {
        await EnsureInitializedAsync();
        var payments = await _database.Table<SalePaymentRecord>()
            .OrderByDescending(payment => payment.CreatedAt)
            .ToListAsync();

        return payments
            .GroupBy(payment => payment.SaleId)
            .ToDictionary(group => group.Key, group => group.First().PaymentMethod);
    }

    public async Task<IReadOnlyList<SalePaymentRecord>> GetSalePaymentsAsync(int saleId)
    {
        await EnsureInitializedAsync();
        return await _database.Table<SalePaymentRecord>()
            .Where(payment => payment.SaleId == saleId)
            .OrderByDescending(payment => payment.CreatedAt)
            .ToListAsync();
    }

    public async Task<IReadOnlyList<SaleItemRecord>> GetSaleItemsAsync(int saleId)
    {
        await EnsureInitializedAsync();
        return await _database.Table<SaleItemRecord>()
            .Where(item => item.SaleId == saleId)
            .OrderBy(item => item.Id)
            .ToListAsync();
    }

    public async Task<(IReadOnlyList<SaleRecord> Sales, IReadOnlyList<SaleItemRecord> Items, IReadOnlyList<SalePaymentRecord> Payments)> GetAnalyticsDataAsync()
    {
        await EnsureInitializedAsync();
        var sales = await _database.Table<SaleRecord>().ToListAsync();
        var items = await _database.Table<SaleItemRecord>().ToListAsync();
        var payments = await _database.Table<SalePaymentRecord>().ToListAsync();
        return (sales, items, payments);
    }

    public async Task<string?> CreateDailyBackupIfDueAsync()
    {
        await EnsureInitializedAsync();
        await _backupLock.WaitAsync();
        try
        {
            Directory.CreateDirectory(BackupDirectory);
            var backupPath = Path.Combine(
                BackupDirectory,
                $"lojavendas-{DateTime.Now:yyyy-MM-dd}.db3");
            if (!File.Exists(backupPath))
                await CreateDatabaseSnapshotAsync(backupPath);

            RemoveExpiredBackups();
            return backupPath;
        }
        finally
        {
            _backupLock.Release();
        }
    }

    public async Task<string> CreateManualBackupAsync()
    {
        await EnsureInitializedAsync();
        await _backupLock.WaitAsync();
        try
        {
            Directory.CreateDirectory(BackupDirectory);
            var backupPath = Path.Combine(
                BackupDirectory,
                $"lojavendas-manual-{DateTime.Now:yyyy-MM-dd-HHmmss}.db3");
            await CreateDatabaseSnapshotAsync(backupPath);
            RemoveExpiredBackups();
            return backupPath;
        }
        finally
        {
            _backupLock.Release();
        }
    }

    public string? GetLatestBackupPath()
    {
        if (!Directory.Exists(BackupDirectory))
            return null;

        return Directory.GetFiles(BackupDirectory, "*.db3")
            .OrderByDescending(File.GetLastWriteTime)
            .FirstOrDefault();
    }

    public async Task<SalePaymentRecord> RegisterDebtPaymentAsync(int saleId, decimal amount, string paymentMethod)
    {
        await EnsureInitializedAsync();
        if (amount <= 0)
            throw new ArgumentException("O valor do pagamento deve ser maior que zero.");
        if (paymentMethod is not ("Dinheiro" or "Pix" or "Cartão"))
            throw new ArgumentException("Selecione uma forma de pagamento válida.");

        SalePaymentRecord? createdPayment = null;
        await _database.RunInTransactionAsync(connection =>
        {
            var sale = connection.Find<SaleRecord>(saleId)
                ?? throw new InvalidOperationException("A venda a prazo não foi encontrada.");
            if (sale.Status != "Pendente")
                throw new InvalidOperationException("Esta dívida já foi quitada.");

            var amountInCents = decimal.ToInt64(decimal.Round(amount * 100m, 0, MidpointRounding.AwayFromZero));
            if (amountInCents <= 0)
                throw new ArgumentException("O valor do pagamento deve ser de pelo menos R$ 0,01.");
            var outstandingInCents = sale.TotalInCents - sale.AmountPaidInCents;
            if (amountInCents > outstandingInCents)
                throw new ArgumentException("O pagamento não pode ser maior que o saldo devedor.");

            var totalPaidInCents = sale.AmountPaidInCents + amountInCents;
            var remainingInCents = sale.TotalInCents - totalPaidInCents;
            createdPayment = new SalePaymentRecord
            {
                SaleId = sale.Id,
                PaymentMethod = paymentMethod,
                AmountInCents = amountInCents,
                TotalPaidInCents = totalPaidInCents,
                OutstandingAfterInCents = remainingInCents,
                SaleTotalInCents = sale.TotalInCents,
                CreatedAt = DateTime.Now
            };
            connection.Insert(createdPayment);
            createdPayment.ReceiptNumber = $"PG-{createdPayment.Id:0000}";
            connection.Update(createdPayment);

            sale.AmountPaidInCents = totalPaidInCents;
            if (remainingInCents == 0)
                sale.Status = "Concluída";
            connection.Update(sale);
        });

        Interlocked.Increment(ref _dataVersion);
        return createdPayment!;
    }

    public async Task<SaleRecord> CreateSaleAsync(SaleInput input, string sellerName)
    {
        await EnsureInitializedAsync();
        if (input.Items.Count == 0)
            throw new ArgumentException("Adicione pelo menos um produto à venda.");
        if (input.PaymentMethod == "Pagar depois" && string.IsNullOrWhiteSpace(input.CustomerName))
            throw new ArgumentException("Informe o nome do cliente para registrar a venda a prazo.");

        SaleRecord? createdSale = null;
        await _database.RunInTransactionAsync(connection =>
        {
            var itemsToInsert = new List<SaleItemRecord>();
            decimal total = 0;
            foreach (var requestedItem in input.Items)
            {
                if (requestedItem.Quantity <= 0)
                    throw new ArgumentException("A quantidade deve ser maior que zero.");

                var product = connection.Find<ProductRecord>(requestedItem.ProductId)
                    ?? throw new InvalidOperationException("Um produto da venda não foi encontrado.");
                if (!product.IsSoldByWeight && requestedItem.Quantity % 1m != 0m)
                    throw new ArgumentException($"O produto {product.Name} é vendido por unidade e requer quantidade inteira.");
                if (product.StockQuantity < requestedItem.Quantity)
                    throw new InvalidOperationException($"Estoque insuficiente para {product.Name} (disponível: {product.StockText}).");

                var subtotal = decimal.Round(product.Price * requestedItem.Quantity, 2, MidpointRounding.AwayFromZero);
                if (subtotal <= 0)
                    throw new ArgumentException($"A quantidade de {product.Name} resulta em um valor menor que R$ 0,01.");

                total += subtotal;
                product.StockQuantity -= requestedItem.Quantity;
                connection.Update(product);

                itemsToInsert.Add(new SaleItemRecord
                {
                    ProductId = product.Id,
                    ProductName = product.Name,
                    SaleUnit = ProductUnits.Normalize(product.SaleUnit),
                    UnitPrice = product.Price,
                    QuantityDecimal = requestedItem.Quantity,
                    Subtotal = subtotal
                });
            }

            var isPayLater = input.PaymentMethod == "Pagar depois";
            var amountPaid = isPayLater ? 0 : input.AmountPaid;
            if (!isPayLater && amountPaid < total)
                throw new ArgumentException("O valor recebido não pode ser menor que o total da venda.");

            var customerName = NormalizeSpaces(input.CustomerName);
            if (isPayLater)
            {
                // Reaproveita a grafia já cadastrada para manter a venda na mesma conta do cliente.
                var key = CustomerKey(customerName);
                var existingName = connection.Table<SaleRecord>()
                    .Where(sale => sale.PaymentMethod == "Pagar depois")
                    .ToList()
                    .Where(sale => CustomerKey(sale.CustomerName) == key)
                    .OrderByDescending(sale => sale.CreatedAt)
                    .Select(sale => sale.CustomerName)
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(existingName))
                    customerName = existingName;
            }

            createdSale = new SaleRecord
            {
                CustomerName = customerName,
                CustomerDocument = NormalizeSpaces(input.CustomerDocument),
                SellerName = sellerName,
                PaymentMethod = input.PaymentMethod,
                Status = isPayLater ? "Pendente" : "Concluída",
                Total = total,
                AmountPaid = amountPaid,
                Change = isPayLater ? 0 : amountPaid - total,
                CreatedAt = DateTime.Now
            };
            connection.Insert(createdSale);
            createdSale.SaleNumber = $"V-{createdSale.Id:0000}";
            connection.Update(createdSale);

            foreach (var item in itemsToInsert)
            {
                item.SaleId = createdSale.Id;
                connection.Insert(item);
            }
        });

        Interlocked.Increment(ref _dataVersion);
        return createdSale!;
    }

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    private static string NormalizeSpaces(string? value) =>
        string.Join(' ', (value ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// Chave de agrupamento do cliente: ignora maiúsculas/minúsculas, acentos e espaços extras.
    /// </summary>
    public static string CustomerKey(string? name)
    {
        var normalized = NormalizeSpaces(name).Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
                builder.Append(char.ToUpperInvariant(character));
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    private static void ValidateProduct(ProductInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 120)
            throw new ArgumentException("Informe o nome do produto com até 120 caracteres.");
        if (string.IsNullOrWhiteSpace(input.Code) || input.Code.Trim().Length > 64)
            throw new ArgumentException("Informe um código de produto com até 64 caracteres.");
        if (string.IsNullOrWhiteSpace(input.Category) || input.Category.Trim().Length > 80)
            throw new ArgumentException("Informe uma categoria com até 80 caracteres.");
        if (input.Price <= 0)
            throw new ArgumentException("O preço deve ser maior que zero.");
        if (input.Stock < 0)
            throw new ArgumentException("O estoque não pode ser negativo.");
        if (!ProductUnits.IsKilogram(input.SaleUnit) && input.Stock % 1m != 0m)
            throw new ArgumentException("Produtos vendidos por unidade devem ter estoque em número inteiro.");
    }

    private async Task CreateDatabaseSnapshotAsync(string destinationPath)
    {
        if (File.Exists(destinationPath))
            throw new IOException("Já existe um arquivo de backup com esse nome.");

        var escapedPath = destinationPath.Replace("'", "''", StringComparison.Ordinal);
        await _database.ExecuteAsync($"VACUUM INTO '{escapedPath}'");
    }

    private void RemoveExpiredBackups()
    {
        var expirationDate = DateTime.Now.AddDays(-30);
        foreach (var backupPath in Directory.GetFiles(BackupDirectory, "*.db3"))
        {
            if (File.GetLastWriteTime(backupPath) < expirationDate)
                File.Delete(backupPath);
        }
    }

    private async Task EnsureInitializedAsync()
    {
        if (_isInitialized)
            return;

        await _initializationLock.WaitAsync();
        try
        {
            if (_isInitialized)
                return;

            await _database.ExecuteScalarAsync<string>("PRAGMA journal_mode=WAL;");
            await _database.ExecuteAsync("PRAGMA synchronous=NORMAL;");
            await _database.CreateTableAsync<ProductRecord>();
            await _database.CreateTableAsync<SaleRecord>();
            await _database.CreateTableAsync<SalePaymentRecord>();
            await _database.CreateTableAsync<SaleItemRecord>();

            // Migra registros criados antes do suporte a venda por quilo (Stock -> StockInGrams).
            await _database.ExecuteAsync("UPDATE Products SET StockInGrams = Stock * 1000 WHERE StockInGrams = 0 AND Stock > 0");
            await _database.ExecuteAsync("UPDATE Products SET SaleUnit = 'un' WHERE SaleUnit IS NULL OR SaleUnit = ''");
            await _database.ExecuteAsync("UPDATE SaleItems SET QuantityInGrams = Quantity * 1000 WHERE QuantityInGrams = 0 AND Quantity > 0");
            await _database.ExecuteAsync("UPDATE SaleItems SET SaleUnit = 'un' WHERE SaleUnit IS NULL OR SaleUnit = ''");
            _isInitialized = true;
        }
        finally
        {
            _initializationLock.Release();
        }
    }
}
