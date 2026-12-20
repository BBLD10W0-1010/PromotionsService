-- Идентификаторы категорий стабильны для примеров каталога и корзины.
INSERT INTO promotions.campaigns(category_id, percent, starts_at, ends_at)
SELECT '00000000-0000-0000-0000-000000000001', p, '2020-01-01Z', '2100-01-01Z'
FROM (VALUES (7), (15)) AS offers(p)
WHERE NOT EXISTS (
    SELECT 1 FROM promotions.campaigns
    WHERE category_id = '00000000-0000-0000-0000-000000000001' AND percent = p
);
