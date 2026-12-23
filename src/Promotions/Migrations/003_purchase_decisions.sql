CREATE TABLE promotions.decisions (
    purchase_id uuid PRIMARY KEY,
    command jsonb NOT NULL,
    result jsonb NOT NULL,
    created_at timestamptz NOT NULL DEFAULT now()
);

-- Результат и запись для отправки фиксируются в той же транзакции, что и списание.
CREATE TABLE promotions.outbox (
    purchase_id uuid PRIMARY KEY REFERENCES promotions.decisions(purchase_id),
    created_at timestamptz NOT NULL DEFAULT now(),
    published_at timestamptz
);
CREATE INDEX outbox_pending ON promotions.outbox(created_at) WHERE published_at IS NULL;
