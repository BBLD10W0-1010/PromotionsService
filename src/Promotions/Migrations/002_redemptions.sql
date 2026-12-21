CREATE TABLE promotions.redemptions (
    purchase_id uuid PRIMARY KEY,
    buyer_id uuid NOT NULL,
    code text NOT NULL REFERENCES promotions.codes(code),
    discount_rub bigint NOT NULL CHECK (discount_rub > 0),
    UNIQUE (code, buyer_id)
);
