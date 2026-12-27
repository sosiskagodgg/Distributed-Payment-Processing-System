namespace Wallet.Domain.Accounts;

public sealed class WalletAccount
{
    // Match the intended PostgreSQL numeric(18,2) storage without implicit rounding.
    private const decimal MaximumAmount = 9_999_999_999_999_999.99m;
    private readonly Dictionary<Guid, WalletOperation> _operations = new();

    public Guid Id { get; }
    public string Currency { get; }
    public decimal Balance { get; private set; }
    public decimal ReservedBalance { get; private set; }
    public decimal AvailableBalance => Balance - ReservedBalance;

    public WalletAccount(Guid id, string currency)
    {
        ValidateId(id, nameof(id));
        Id = id;
        Currency = NormalizeCurrency(currency);
    }

    public static WalletAccount Restore(
        Guid id, string currency, decimal balance, decimal reservedBalance,
        IEnumerable<WalletOperation> operations)
    {
        var account = new WalletAccount(id, currency);
        foreach (var operation in operations)
        {
            account.ValidatePayment(operation.OperationId, operation.Amount, currency);
            if (!Enum.IsDefined(operation.Status) || !account._operations.TryAdd(operation.OperationId, operation))
                throw new ArgumentException("Некорректная история операций счёта.", nameof(operations));
        }

        var expectedBalance = account._operations.Values.Sum(operation => operation.Status switch
        {
            WalletOperationStatus.Credited => operation.Amount,
            WalletOperationStatus.Debited => -operation.Amount,
            _ => 0m
        });
        var expectedReserve = account._operations.Values
            .Where(operation => operation.Status == WalletOperationStatus.Reserved)
            .Sum(operation => operation.Amount);

        if (balance < 0 || balance > MaximumAmount || reservedBalance < 0 || reservedBalance > balance ||
            balance != expectedBalance || reservedBalance != expectedReserve)
            throw new ArgumentException("Остатки счёта не совпадают с историей операций.");

        account.Balance = balance;
        account.ReservedBalance = reservedBalance;
        return account;
    }

    public WalletOperation? FindOperation(Guid operationId) =>
        _operations.GetValueOrDefault(operationId);

    public WalletOperation Reserve(Guid operationId, decimal amount, string currency)
    {
        ValidatePayment(operationId, amount, currency);
        if (_operations.TryGetValue(operationId, out var existing))
        {
            if (existing.Amount != amount || existing.Status == WalletOperationStatus.Credited)
                throw ConflictingOperation();

            // A retry must not recreate a hold that has already been settled or released.
            return existing;
        }

        if (amount > AvailableBalance)
            throw new WalletOperationException("insufficient_funds", "Недостаточно доступных средств.");

        var operation = new WalletOperation(operationId, amount, WalletOperationStatus.Reserved);
        _operations.Add(operationId, operation);
        ReservedBalance += amount;
        return operation;
    }

    public WalletOperation Debit(Guid operationId) =>
        FinishReservation(operationId, WalletOperationStatus.Debited);

    public WalletOperation Release(Guid operationId) =>
        FinishReservation(operationId, WalletOperationStatus.Released);

    public WalletOperation RefundDebit(Guid operationId, decimal amount, string currency)
    {
        ValidatePayment(operationId, amount, currency);
        if (!_operations.TryGetValue(operationId, out var operation) || operation.Amount != amount)
            throw ConflictingOperation();

        if (operation.Status == WalletOperationStatus.Refunded)
            return operation;
        if (operation.Status != WalletOperationStatus.Debited)
            throw new WalletOperationException("invalid_operation_state", "Возврат возможен только после списания.");
        if (Balance + amount > MaximumAmount)
            throw new WalletOperationException("balance_limit", "Превышен допустимый баланс счёта.");

        var refunded = operation with { Status = WalletOperationStatus.Refunded };
        _operations[operationId] = refunded;
        Balance += amount;
        return refunded;
    }

    public WalletOperation Credit(Guid operationId, decimal amount, string currency)
    {
        ValidatePayment(operationId, amount, currency);
        if (_operations.TryGetValue(operationId, out var existing))
        {
            if (existing.Amount != amount || existing.Status != WalletOperationStatus.Credited)
                throw ConflictingOperation();

            return existing;
        }

        var balance = Balance + amount;
        if (balance > MaximumAmount)
            throw new WalletOperationException("balance_limit", "Превышен допустимый баланс счёта.");

        var operation = new WalletOperation(operationId, amount, WalletOperationStatus.Credited);
        _operations.Add(operationId, operation);
        Balance = balance;
        return operation;
    }

    private WalletOperation FinishReservation(Guid operationId, WalletOperationStatus status)
    {
        ValidateId(operationId, nameof(operationId));
        if (!_operations.TryGetValue(operationId, out var operation))
            throw new WalletOperationException("reservation_not_found", "Резерв не найден.");

        if (operation.Status == status) return operation;
        if (operation.Status != WalletOperationStatus.Reserved)
            throw new WalletOperationException("invalid_operation_state", "Операция не является активным резервом.");

        var updated = operation with { Status = status };
        _operations[operationId] = updated;
        ReservedBalance -= operation.Amount;
        if (status == WalletOperationStatus.Debited)
            Balance -= operation.Amount;

        return updated;
    }

    private void ValidatePayment(Guid operationId, decimal amount, string currency)
    {
        ValidateId(operationId, nameof(operationId));
        if (amount <= 0 || amount > MaximumAmount || decimal.Round(amount, 2) != amount)
            throw new ArgumentOutOfRangeException(nameof(amount), "Сумма должна быть положительной и укладываться в numeric(18,2).");

        if (NormalizeCurrency(currency) != Currency)
            throw new ArgumentException("Валюта операции не совпадает с валютой счёта.", nameof(currency));
    }

    private static void ValidateId(Guid id, string parameter)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("Идентификатор не может быть пустым.", parameter);
    }

    private static string NormalizeCurrency(string currency)
    {
        if (currency is null || currency.Length != 3 || currency.Any(c => !char.IsAsciiLetter(c)))
            throw new ArgumentException("Код валюты должен состоять из трёх латинских букв.", nameof(currency));

        return currency.ToUpperInvariant();
    }

    private static WalletOperationException ConflictingOperation() =>
        new("operation_conflict", "Этот идентификатор уже использован для операции с другими параметрами.");
}
