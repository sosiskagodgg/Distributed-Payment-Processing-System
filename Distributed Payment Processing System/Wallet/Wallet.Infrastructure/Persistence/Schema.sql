CREATE TABLE IF NOT EXISTS wallet_accounts (
    id uuid PRIMARY KEY,
    currency varchar(3) NOT NULL CHECK (currency ~ '^[A-Z]{3}$'),
    balance numeric(18,2) NOT NULL CHECK (balance >= 0),
    reserved_balance numeric(18,2) NOT NULL CHECK (reserved_balance >= 0 AND reserved_balance <= balance)
);

CREATE TABLE IF NOT EXISTS wallet_operations (
    account_id uuid NOT NULL REFERENCES wallet_accounts(id),
    operation_id uuid NOT NULL,
    amount numeric(18,2) NOT NULL CHECK (amount > 0),
    status varchar(8) NOT NULL CHECK (status IN ('Reserved', 'Debited', 'Released', 'Credited')),
    PRIMARY KEY (account_id, operation_id)
);
