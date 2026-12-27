CREATE INDEX campaigns_by_category ON promotions.campaigns(category_id)
    INCLUDE (percent, starts_at, ends_at);
