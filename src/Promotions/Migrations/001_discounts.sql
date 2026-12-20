CREATE TABLE promotions.campaigns (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    category_id uuid NOT NULL,
    percent integer NOT NULL CHECK (percent BETWEEN 1 AND 100),
    starts_at timestamptz NOT NULL,
    ends_at timestamptz NOT NULL CHECK (ends_at > starts_at)
);

CREATE TABLE promotions.codes (
    code text PRIMARY KEY,
    category_ids uuid[] NOT NULL CHECK (cardinality(category_ids) > 0),
    percent integer NOT NULL CHECK (percent BETWEEN 1 AND 100),
    use_limit integer NOT NULL CHECK (use_limit > 0),
    remaining integer NOT NULL CHECK (remaining BETWEEN 0 AND use_limit),
    expires_at timestamptz
);
