-- Etapa 0 — conferir o DDL real de produção. SÓ LEITURA: nada aqui altera dado
-- ou estrutura. Rodar com um cliente MySQL apontado na produção, não pelo worker.
--
-- Por que existe: prisma/migrations/0000_baseline/migration.sql tem 0 bytes.
-- Nada no repositório prova que as uniques declaradas em schema.prisma existem
-- no RDS — e todo o modelo de escrita (DELETE por fatia + INSERT) assume que sim.

-- ---------------------------------------------------------------------------
-- 1. O DDL das tabelas de escrita. Comparar cada UNIQUE KEY com o @@unique
--    correspondente em prisma/schema.prisma, coluna por coluna e na ordem.
-- ---------------------------------------------------------------------------
SHOW CREATE TABLE `ad_metrics`;
SHOW CREATE TABLE `ad_conversion_metrics`;
SHOW CREATE TABLE `ad_entities`;
SHOW CREATE TABLE `ga4_source_metrics`;
SHOW CREATE TABLE `ga4_event_metrics`;
SHOW CREATE TABLE `ga4_transactions`;
SHOW CREATE TABLE `ga4_transaction_items`;
SHOW CREATE TABLE `ga4_product_event_daily`;
SHOW CREATE TABLE `ecommerce_orders`;
SHOW CREATE TABLE `ecommerce_order_items`;
SHOW CREATE TABLE `ecommerce_order_coupons`;
SHOW CREATE TABLE `sync_ledger`;
SHOW CREATE TABLE `sync_jobs`;
SHOW CREATE TABLE `appsflyer_raw_pulls`;

-- ---------------------------------------------------------------------------
-- 2. Se uma unique faltar, ela já foi violada? Qualquer linha aqui prova que o
--    motor TS vem gravando dobrado hoje.
-- ---------------------------------------------------------------------------
SELECT account_id, platform, date, hour, entity_level,
       campaign_platform_id, adgroup_platform_id, ad_platform_id, COUNT(*) c
  FROM ad_metrics
 WHERE date >= DATE_SUB(UTC_DATE(), INTERVAL 60 DAY)
 GROUP BY 1,2,3,4,5,6,7,8
HAVING c > 1
 LIMIT 50;

SELECT account_id, platform, external_order_id, COUNT(*) c
  FROM ecommerce_orders
 GROUP BY 1,2,3
HAVING c > 1
 LIMIT 50;

-- ---------------------------------------------------------------------------
-- 3. Portão Apple Ads: o C# apaga ad_conversion_metrics de apple_ads e nunca
--    reinsere. O adapter TS também não escreve ali, então o DELETE está certo.
--    Resultado vazio = confirmado. Qualquer linha = parar e rever.
-- ---------------------------------------------------------------------------
SELECT granularity, COUNT(*)
  FROM ad_conversion_metrics
 WHERE platform = 'apple_ads'
 GROUP BY granularity;
