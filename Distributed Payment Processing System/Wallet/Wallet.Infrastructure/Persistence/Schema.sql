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
    status varchar(8) NOT NULL CHECK (status IN ('Reserved', 'Debited', 'Released', 'Credited', 'Refunded')),
    PRIMARY KEY (account_id, operation_id)
);

-- Upgrade the existing development schema as well as a fresh database.
ALTER TABLE wallet_operations DROP CONSTRAINT IF EXISTS wallet_operations_status_check;
ALTER TABLE wallet_operations ADD CONSTRAINT wallet_operations_status_check
    CHECK (status IN ('Reserved', 'Debited', 'Released', 'Credited', 'Refunded'));

-- No account FK: a destination may not exist when its credit is cancelled.
CREATE TABLE IF NOT EXISTS wallet_cancelled_credits (
    account_id uuid NOT NULL,
    operation_id uuid NOT NULL,
    sender_account_id uuid NOT NULL REFERENCES wallet_accounts(id),
    PRIMARY KEY (account_id, operation_id),
    UNIQUE (sender_account_id, operation_id)
);
