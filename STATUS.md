# Mkt.Sync — status em 8 dez 2026

Handoff para continuar o motor de sync em .NET. O plano de fundo continua em `~/.cursor/plans/sync_engine_em_.net_1f8375ac.plan.md`.

Parada em 8 dez: a chave de posse existe e está em `next`. As lojas já foram conferidas num dia real. GA4, Google Ads, Meta, TikTok, RTB House, Apple Ads, Pinterest, AppsFlyer, Microsoft Ads e OpenAI Ads estão escritos e cobertos por teste. `dotnet test` passou com 291 testes e não chamou essas APIs. Nenhum desses dias reais foi conferido. A primeira passagem de cada anúncio é um dia fechado, só diário. A da AppsFlyer usa `--metrics-only`. Sem fila e sem mudança no Next.

## Decisão

O motor de ingestão sai do Next.js e vira uma aplicação .NET, testada sozinha antes de qualquer mudança no dashboard.

- **Agora (fase 1):** provar a coleta de cada plataforma no .NET, com disparo manual, antes de agendar. O Next segue dono da fila em produção.
- **VTEX, Shopify, Uappi, Uoou, Nuvemshop e Tray:** a coleta está completa e conferida num dia real. Pedidos, itens, cupons, catálogo, identidade, histórico de cliente e ledger do dia. Sem planner e sem cron. A Uappi não copia o protocolo das outras: JWT que se revoga, dia civil sem fuso, subpedido e desconto rateado. A Uoou também não: `channelCode` autentica mas a lista traz todos os canais, e o crédito de troca só sai da receita quando a conta pede. A Nuvemshop também não: a página segue o header `Link`, o pedido já vem completo e o dia não é apagado. A Tray também não: o token vai na query, cada pedido pede `/complete`, e o dia completo substitui o intervalo.
- **GA4:** a coleta diária está escrita, com teste, e ainda não foi conferida contra um dia real.
- **Google Ads:** a coleta diária e a horária estão escritas. A conferência contra um dia real ainda não rodou: a cota de 15 mil operações é a mesma da produção. A primeira passagem é um dia fechado, só `--granularity daily`.
- **Meta Ads:** a coleta diária e a horária estão escritas. A cota de uso (`X-Business-Use-Case-Usage`) é a mesma da produção. A primeira passagem é um dia fechado, só `--granularity daily`. O horário está no mesmo coletor; o padrão do CLI é só o diário.
- **TikTok Ads:** a coleta diária e a horária estão escritas. `dotnet test` passou com 175 testes em 7 dez 2026 e não chamou a Marketing API. A cota Basic (10 req/s, 600/min) é a mesma da produção; o coletor fica em 8/s e 500/min. A primeira passagem é um dia fechado, só `--granularity daily`. O dia só substitui o banco quando a paginação, o corte de 20 mil e o gasto fecharam.
- **RTB House:** a coleta diária e a horária estão escritas. `dotnet test` passou com 192 testes em 7 dez 2026 e não chamou a Panel API. O login Basic é o mesmo do Next; o coletor fica em 20 req/min e uma chamada de stats por vez. A primeira passagem é um dia fechado, só `--granularity daily`. O dia só substitui o banco quando o detalhe fecha com o summary.
- **Apple Ads:** a coleta diária e a horária estão escritas. `dotnet test` passou com 209 testes em 7 dez 2026 e não chamou a Platform API. O JWT fica em memória. O coletor fica em 20 req/min, abaixo das 60/min do Next. A primeira passagem é um dia fechado, só `--granularity daily`. O dia só substitui o banco quando a paginação e o relatório sem granularidade fecham com o detalhe.
- **Pinterest Ads:** a coleta diária e a horária estão escritas. O access token não é renovado. O coletor fica em 4 req/s e 200/min, abaixo dos 300/min de `ads_analytics` que o Next também usa. A primeira passagem é um dia fechado, só `--granularity daily`. O dia só substitui o banco quando o gasto em microunidades, as impressões e os cliques das campanhas fecham com o total da conta.
- **AppsFlyer:** a coleta diária está escrita. Não há horário. `dotnet test` passou com 234 testes em 7 dez 2026 e não chamou a hq1. O token V2 não é gravado de volta. O coletor fica em 10 req/min, abaixo das 30/min do Next. A primeira passagem é um dia fechado, com `--metrics-only`, para não gastar a cota de raw. O dia só substitui as métricas quando o detalhe fecha com o controle de `install_time`. As compras só são trocadas quando os três relatórios de hoje ou ontem voltam abaixo de 1 milhão de linhas.
- **Microsoft Ads:** a coleta diária e a horária estão escritas. `dotnet test` passou com 246 testes em 7 dez 2026 e não chamou a Reporting API. O access token fica em memória e não é gravado de volta. O coletor fica em 1 req/s e 40/min, abaixo das 60/min do Next, com dois relatórios em geração. A primeira passagem é um dia fechado, só `--granularity daily`. O dia só substitui o banco quando o summary da campanha fecha com a soma das campanhas.
- **OpenAI Ads:** a coleta diária e a horária estão escritas. `dotnet test` passou com 257 testes em 7 dez 2026 e não chamou a Advertiser API. A API key não é gravada de volta. O coletor fica em 4 req/s e 240/min, abaixo dos 300/min do Next e dos 600/min por endpoint. A primeira passagem é um dia fechado, só `--granularity daily`. O dia só substitui o banco quando o detalhe de anúncio, somado à campanha, fecha com o insight da conta.
- **Depois:** conferir GA4, Google Ads, Meta, TikTok, RTB House, Apple Ads, Pinterest, AppsFlyer, Microsoft Ads e OpenAI Ads num dia real. O agendamento (fila, planner, dispatcher) entra quando a coleta estiver conferida. Aí o Next vira proxy e o cutover é um flip único.

Não criar repositório git próprio ainda. Não alterar rotas, crons ou `src/lib/sync/` do Next nesta fase.

## Onde está

Pasta `mkt-sync/` na raiz de `mkt-dashboard`. A linha `/mkt-sync/` no `.gitignore` do dashboard já está commitada e deixa a pasta invisível ao git daqui. Fora isso, o working tree tem `lojas-torra-perda-utm-ga4-por-dia.xlsx` sem rastrear. O motor .NET não tem repositório próprio.

- Solução: `mkt-sync/Mkt.Sync.sln`
- SDK: .NET 10 (`global.json` pede `10.0.101`, roll-forward na mesma feature). Não há SDK 8 na máquina.
- Um processo só: `Mkt.Sync.Host` sobe a API e o dispatcher. `Sync:DispatcherEnabled` nasce `false`.

```bash
dotnet test mkt-sync/Mkt.Sync.sln
dotnet run --project mkt-sync/src/Mkt.Sync.Host --launch-profile http
```

HTTP local: `http://localhost:5216`.

## Configuração

O host lê `ENCRYPTION_KEY` do `.env` e do `.env.local` do dashboard. `DATABASE_URL` só é lido de `mkt-sync/.env`. O URL do dashboard e o da variável de processo são ignorados, mesmo que apontem para produção. `SyncDatabase` recusa host que não seja `127.0.0.1`, `localhost` ou `::1`. Nada de segredo em `appsettings.json`.

O MySQL local sobe com `docker compose up -d` em `mkt-sync/` (imagem `mysql:8.4`, porta `127.0.0.1:3307`, banco `mkt_sync`). Não há script neste projeto que abra o MySQL de produção.

A sonda e o health continuam em sessão `READ ONLY`. A coleta VTEX, a Shopify, a Uappi, a Uoou, a Nuvemshop, a Tray, a GA4, a do Google Ads, a do Meta, a do TikTok, a da RTB House, a da Apple Ads, a do Pinterest, a da AppsFlyer, a da Microsoft Ads e a do OpenAI Ads gravam no mesmo MySQL local, por uma sessão de escrita que também recusa host que não seja loopback. O Next.js não usa esse banco.

Chamar a API de verdade a partir daqui ainda mexe no token que a produção usa. A coleta da Tray não chama `GET /auth`: renovar rotaciona o refresh token que o Next ainda usa. Uappi revoga o JWT anterior. A Uoou não rotaciona o token, mas o teto de 3 req/s e 180 req/min é do token e é compartilhado com o sync do Next. A Nuvemshop também não rotaciona o token, mas o balde de 40 requisições, com recarga de 2/s, é da loja e é compartilhado com o sync do Next. O teto da Tray é 180 req/min e 10 mil req/dia por loja; o coletor para em 150/min. A GA4 renova o access token do Google em memória e não grava: isso não gira o refresh token. A cota da propriedade (10 requisições simultâneas e os tokens da Data API) é a mesma que o sync do Next usa; o coletor deixa 2 vagas. O Google Ads também renova o access token em memória. Cada searchStream conta 1 das 15 mil operações/dia do developer token, as mesmas da produção; o coletor para em 2.000. O Meta não renova o token: o access token de `meta_connections` é o mesmo que o sync do Next usa, e o header `X-Business-Use-Case-Usage` é cota de tempo de processamento por app e negócio, compartilhada. O coletor espera o tempo anunciado em vez de insistir. O TikTok também não renova: o access token de `tiktok_connections` é o mesmo do Next. `40100` e `40016` esperam 5 minutos; `40133` espera 1 minuto. Três bloqueios de 5 minutos seguidos param o run. A RTB House não renova: a senha de `rtb_house_connections` é a mesma do Next, lida e não gravada de volta. Não há QPS publicado; `429` traz `X-Resource-Usage` e o coletor espera a janela anunciada. Três `429` seguidos param o run. A AppsFlyer não renova o token: o API token V2 de `appsflyer_connections` é o mesmo do Next, lido e não gravado de volta. O raw de in-app divide a cota diária com o sync do Next; o coletor fica em 10 req/min e não repete a mensagem de limite diário. A OpenAI Ads não renova a key: a API key de `openai_connections` é a mesma do Next, lida e não gravada de volta. A cota de 600 req/min por endpoint é a mesma da produção; o coletor fica em 4 req/s e 240/min. O banco local não protege contra isso.

## O que já funciona

### 1. Estrutura

| Projeto | Papel |
|---|---|
| `src/Mkt.Sync.Host` | API + `Hosting/DispatcherWorker`, mais os CLIs de loja, o `ga4`, o `google-ads`, o `meta`, o `tiktok`, o `rtb-house`, o `apple-ads`, o `pinterest`, o `appsflyer`, o `microsoft-ads` e o `openai-ads` |
| `src/Mkt.Sync.Core` | Crypto, contratos de conexão, dia no fuso, classificação de cliente e regras VTEX, Shopify, Uappi, Uoou, Nuvemshop, Tray, GA4, Google Ads, Meta, TikTok, RTB House, Apple Ads, Pinterest, AppsFlyer, Microsoft Ads e OpenAI Ads. Fila, planner e dispatcher ainda não existem; o plano está em `AGENDAMENTO.md` |
| `src/Mkt.Sync.Persistence` | MySQL (MySqlConnector 3.0). Leitura de contas e a gravação local dos pedidos, do dia GA4, do dia Google Ads, do dia Meta, do dia TikTok, do dia RTB House, do dia Apple Ads, do dia Pinterest, do dia AppsFlyer, do dia Microsoft Ads e do dia OpenAI Ads, com a plataforma no `INSERT` |
| `src/Mkt.Sync.Adapters` | Sondas por plataforma, a coleta OMS/catálogo da VTEX, a Admin GraphQL da Shopify, a REST v2 da Uappi, a REST v1 da Uoou, a REST v1 da Nuvemshop, a web_api da Tray, a Data API do GA4, o searchStream do Google Ads, a Graph v25 do Meta, o relatório síncrono v1.3 do TikTok, a Panel API v5 da RTB House, a Platform API da Apple Ads, a Analytics v5 do Pinterest, a Master API v4 da AppsFlyer, o Reporting SOAP da Microsoft Ads e a Advertiser API do OpenAI Ads |
| `tests/Mkt.Sync.Tests` | xUnit |

### 2. Decrypt e banco

`TokenCipher` replica `src/lib/encryption.ts`: AES-256-GCM, formato `iv:authTag:cipher` em hex, IV 12 bytes, tag 16, chave hex de 32 bytes.

Prova feita:

- Vetores gerados pelo `crypto` do Node, inclusive texto com acento.
- Ciphertext cifrado no C# aberto pelo Node.
- Cinco segredos reais (`google_connections.client_secret`, `developer_token`, `refresh_token`, `meta_connections.app_secret`, `access_token`) com o mesmo hash do decrypt do Node. O teste compara hash, não imprime o segredo.
- `GET /health/ready` devolve coluna e tamanho do texto puro, nunca o valor.

### 3. Sonda de conexão

Contrato para o front usar depois, sem trazer métricas, pedidos ou listas de contas. Uma chamada mínima por plataforma vinculada à conta. O status do Next não é atualizado.

- `GET /v1/accounts/{accountId}/connections`
- `GET /v1/accounts/{accountId}/connections/{platform}`
- `GET /v1/connections` — todas as contas

Cada item: `accountId`, `accountName`, `accountStatus`, `platform`, `target`, `state` (`up` ou `down`), `statusCode`, `message`.

Plataformas, no mesmo id do `src/lib/sync/types.ts`: `ga4`, `google_ads`, `meta`, `tiktok`, `pinterest`, `microsoft_ads`, `openai_ads`, `rtb_house`, `apple_ads`, `appsflyer`, `vtex`, `shopify`, `nuvemshop`, `uappi`, `tray`, `uoou`.

A AppsFlyer entra quando `accounts.appsflyer_connection_id` está preenchido. Cada app de `account_appsflyer_apps` vira uma sonda, e os apps da mesma conexão compartilham um único `GET https://hq1.appsflyer.com/api/mng/apps`. O token vai no `Authorization: Bearer` e não volta na resposta. Sem app ligado, a sonda fica `down` e não chama a API. Token recusado (401 ou 403) ou lista vazia também fica `down`. App ligado que não aparece na lista fica `down`; os outros apps da mesma lista continuam `up`.

Contas Meta extras em `account_meta_ad_accounts` entram como outra sonda `meta`, com outro `target`.

Paralelismo 6. Access token de Google, Microsoft e Apple é renovado uma vez por conexão e reutilizado na mesma requisição. Shopify Admin API `2026-10` (a constante do Node ainda é `2025-01` e já estaria vencida). GA4 usa Admin API `properties/{id}`, não um relatório. Google Ads faz `SELECT customer.id FROM customer LIMIT 1`.

Cuidados que a próxima sessão não pode esquecer:

- **Tray:** se `tray_access_token_expires_at` já passou, a sonda responde `down` e não renova. Renovar rotaciona o refresh token. Persistir o token novo quebraria o motor TS se a escrita falhar no meio; não persistir invalida o token que o Next ainda usa.
- **Uappi:** `POST /v2/auth` revoga o JWT anterior na API deles. As duas lojas responderam `up`. Um sync TS em andamento pode tomar 401 e pedir token de novo.
- **VTEX:** App Key e App Token estão em texto puro na tabela `accounts`. O resto das credenciais passa pelo decrypt.

### Resultado da passagem de 25 nov 2026

130 sondas, 122 `up`, 8 `down`. As quedas são recusa da API, não falha da sonda.

| Plataforma | Up | Down |
|---|---:|---:|
| ga4 | 25 | 3 |
| google_ads | 25 | 2 |
| meta | 25 | 1 |
| vtex | 12 | 0 |
| shopify | 7 | 1 |
| tiktok | 7 | 0 |
| pinterest | 5 | 1 |
| microsoft_ads | 3 | 0 |
| nuvemshop | 3 | 0 |
| openai_ads | 3 | 0 |
| tray | 2 | 0 |
| uappi | 2 | 0 |
| apple_ads | 1 | 0 |
| rtb_house | 1 | 0 |
| uoou | 1 | 0 |

Quedas:

- Beauty In (ativa): GA4 e Google Ads, 403, sem permissão.
- Taiff (ativa): Google Ads 403; Meta 403, a conta não concedeu `ads_read` / `ads_management`.
- Dadri Shop (inativa): GA4 403; Pinterest 403, sem acesso à conta de anúncio.
- Sem Costura (inativa): GA4 403; Shopify 401.

## Banco local em 26 nov 2026

Cópia feita a partir do MySQL 8.4.8 de produção. 28 contas. Chaves presentes: VTEX 12, Shopify 8, Nuvemshop 3, Uappi 2, Tray 2, Uoou 1, mais um refresh Google e um access token Meta. `ad_metrics` e `sync_jobs` seguem vazios. O dump não ficou em disco.

Em 6 dez 2026, `ecommerce_orders` no MySQL local tem 1.312 pedidos VTEX (Ansarah em 24 nov e Lojas Torra em 29 nov), 4 Shopify (Oca Run em 27 nov), 38 Uappi (Legendarios em 1 dez), 35 Uoou (Luleg em 4 dez), 5 Nuvemshop (Ryzi em 30 nov) e 5 Tray (Comac em 4 dez).

## 4. VTEX — coleta completa

Disparo manual, sem fila:

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- vtex --account ID --from YYYY-MM-DD --to YYYY-MM-DD
```

Cobre o que `src/lib/sync/vtex-sync.ts` faz num dia: listagem OMS com teto de 30 páginas, hostname, marketplace gravado, desconto, canal, SKU, link de produto, primeira compra por documento, novo/recorrente, pedidos, itens, cupons, catálogo e `customer_order_history`. O ledger do dia vai para `sync_ledger`. Não cria `sync_jobs`. `Sync:DispatcherEnabled` continua `false`.

Conferência só de leitura contra a produção, em `mkt-sync/scripts/diff-vtex-day.mjs`. O processo C# não abre o banco online.

- Ansarah, 24 nov 2026: 9 pedidos, iguais ao online.
- Lojas Torra, 29 nov 2026: 1.303 pedidos dos dois lados. 1.074 iguais. 198 só mudaram de status. 31 mudaram de item ou valor pelo totalizador `Change` da VTEX; o online estava com a lista anterior. O sync do Next regravou depois e ficou igual ao local.

App Key e App Token da VTEX não rotacionam nessa leitura. O teto de 5.000 req/min é da conta e é compartilhado com o sync do Next.

## 5. Shopify — coleta completa

Disparo manual, sem fila:

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- shopify --account ID --from YYYY-MM-DD --to YYYY-MM-DD
```

Cobre o que `src/lib/sync/shopify-sync.ts` faz num dia: Admin GraphQL `2026-10`, página de 10 com redução se o custo passar de 1000, até 4 dias em paralelo, pedidos, itens, cupons, catálogo, UTMs, pagamento, país, CPF/CNPJ e primeiro pedido do cliente. Draft (`shopify_draft_order`) é gravado; o filtro de leitura já existe. O ledger do dia vai para `sync_ledger` com `platform = 'shopify'`. Não cria `sync_jobs`.

A query pede `localizationExtensions` e `localizedFields`. O documento usa o primeiro CPF/CNPJ válido, na ordem extensão, campo localizado, metafield `custom.document` e atributo de checkout. O token do Custom App passa pelo decrypt e, se estiver em texto puro, segue cru. Essa leitura não rotaciona o token. O balde de pontos é da loja e é compartilhado com o sync do Next.

Conferência só de leitura contra a produção, em `mkt-sync/scripts/diff-shopify-day.mjs`. O processo C# não abre o banco online.

- Oca Run, 27 nov 2026: 4 pedidos, 4 itens, 3 SKUs. Iguais ao online no status, canal, totais, cupons e itens. Documento, primeiro pedido, país, pagamento e UTM também bateram.

## 6. Uappi — coleta completa

Disparo manual, sem fila:

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- uappi --account ID --from YYYY-MM-DD --to YYYY-MM-DD
```

Cobre o que `src/lib/sync/uappi-sync.ts` faz num dia, com o protocolo da WapStore, não o da VTEX. Um JWT por processo (`POST /v2/auth` revoga o anterior; vale 30 min, renovamos aos 28). O CLI avisa isso antes da primeira chamada. A base é a da loja, com `App-Token`. O filtro é `dataEmissao=YYYY-MM-DD`, data pura; a hora sem offset entra no fuso da conta. A lista já traz o pedido. Subpedido vira `idPedido:subpedido`. O desconto do item é rateado a partir de `valores`, sem promoção de frete. "Pago" no relatório continua sendo o texto do status, não `approved_at`. Canal de venda é gravado em todo pedido; o filtro de varejo/atacado fica na leitura. Até 250 permalinks em `GET /v2/products/{id}`. Três dias em paralelo, gravação em série, e o dia civil é substituído quando a listagem fecha. O ledger vai para `sync_ledger` com `platform = 'uappi'`. Não cria `sync_jobs`.

Essa leitura revoga o JWT que o sync do Next da mesma loja esteja usando. O limite de 120 req/min da listagem (60 no detalhe) é da loja e é compartilhado.

Conferência só de leitura contra a produção, em `mkt-sync/scripts/diff-uappi-day.mjs`. O processo C# não abre o banco online.

- Legendarios, 1 dez 2026: 38 pedidos, 73 itens, 50 SKUs. Iguais ao online no id (inclusive sufixo de subpedido), status, descrição, canal, totais, cupom e itens, com o desconto rateado do item.

## 7. Uoou — coleta completa

Disparo manual, sem fila:

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- uoou --account ID --from YYYY-MM-DD --to YYYY-MM-DD
```

Cobre o que `src/lib/sync/uoou-sync.ts` faz num dia, com o protocolo da API v1, não o da VTEX. A base padrão é `https://api.uoou.com.br/api/v1`. Toda chamada manda `token` e `channelCode`. O header autentica, mas a listagem devolve todos os canais da loja; o pedido só entra se `channel.code` bater com `uoou_channel_code`. O valor gravado em `sales_channel` é `marketplace_name`, senão o nome do canal, senão o código. O filtro de status de pagamento continua na leitura.

O crédito de troca só sai da receita quando `order_filters` tem `excludeExchangeCredit: true`. Entra a soma dos pagamentos `method_type: credit` e `state: completed`, e só se existir `credits[].type = credit_return`, limitada ao total do pedido. Esse valor sai do total e é rateado nas linhas, sem deixar item negativo quando o crédito também cobriu frete. Pix e cartão não contam como crédito. Com a flag desligada, o total da API entra inteiro.

Valores em centavos. A data do pedido e do filtro é `completed_at`. O filtro é `criteria[completedAtFrom|To]=YYYY-MM-DD` no fuso da conta; o recorte do instante é local. Data com offset vale como veio; data sem offset entra no fuso da conta. A página é de 50 (pedir 100 é ignorado) e o envelope `pages` decide se continua. Dois dias em paralelo, gravação em série, e o dia civil é substituído quando a listagem fecha. Catálogo (slug, GTIN, marca, categorias) vem de `GET /products/{id}` e das taxonomias, no máximo 250 produtos; falha de catálogo não derruba o pedido. O id externo é `number`, com o id opaco em `sequence`. O ledger vai para `sync_ledger` com `platform = 'uoou'`. Não cria `sync_jobs`.

O token não rotaciona. O teto de 3 req/s e 180 req/min é do token e é compartilhado com o sync do Next.

Conferência só de leitura contra a produção, em `mkt-sync/scripts/diff-uoou-day.mjs`. O processo C# não abre o banco online.

- Luleg, 4 dez 2026, com crédito de troca descontado: 35 pedidos, 41 itens, 31 SKUs. A lista trouxe 36 e um ficou de fora do dia. Iguais ao online no id, status, descrição, canal, totais, cupom e itens.

## 8. Nuvemshop — coleta completa

Disparo manual, sem fila:

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- nuvemshop --account ID --from YYYY-MM-DD --to YYYY-MM-DD
```

Cobre o que `src/lib/sync/nuvemshop-sync.ts` faz num dia, com o protocolo da API v1, não o da VTEX. A base padrão é `https://api.tiendanube.com/v1/{store_id}`. O header é `Authentication: bearer`, com `User-Agent` obrigatório. O token não rotaciona. A lista é `GET /orders` com `created_at_min` e `created_at_max` no dia civil da conta, `status=any` e página de 200. A próxima página vem do header `Link` (`rel="next"`); sem ele, a página só avança quando veio cheia. O pedido já traz produtos, cliente e endereço, então não há busca de catálogo. Três dias em paralelo, gravação em série. O dia não é apagado: pedido que sumiu da API permanece. O ledger vai para `sync_ledger` com `platform = 'nuvemshop'`. Não cria `sync_jobs`.

Hora com offset vale como veio. Hora sem offset fica em UTC, porque o sync do Next usa `new Date` e o worker de produção roda na Vercel. O nome localizado usa o primeiro idioma do objeto, como o sync atual, que não grava `main_language`. O canal gravado é `app:{id}` quando `app_id` é verdadeiro; o número 0 não vira canal e a string `"0"` vira. O frete do cliente, mesmo zero, prevalece sobre o frete da loja. Cupom sai de `coupon[].code`. UTM, quando existe, sai da `note`. O SKU contado é o `variant_id`.

O balde de 40 requisições, com recarga de 2/s, é da loja e é compartilhado com o sync do Next.

Conferência só de leitura contra a produção, em `mkt-sync/scripts/diff-nuvemshop-day.mjs`. O processo C# não abre o banco online.

- Ryzi, 30 nov 2026: 5 pedidos, 6 itens, 6 SKUs. Iguais ao online no id, status, descrição, canal, totais, cupom, pagamento, datas e itens. Dois clientes recorrentes ficaram como novos no local: a cópia da base não tem as compras anteriores deles (janeiro a maio).

## 9. Tray — coleta completa

Disparo manual, sem fila:

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- tray --account ID --from YYYY-MM-DD --to YYYY-MM-DD
```

Cobre o que `src/lib/sync/tray-sync.ts` faz num dia, com o protocolo da web_api, não o da VTEX. O `access_token` vai na query. A coleta não chama `GET /auth`: essa rota rotaciona o par de tokens e invalidaria o refresh que o Next ainda usa. Access token vencido, dentro da folga de 10 minutos, ou refresh já vencido, encerra o comando antes da primeira chamada. Um 401 no meio do dia encerra o dia e não grava.

A lista é `GET /orders` com `date` no dia civil da conta (`YYYY-MM-DD 00:00:00,YYYY-MM-DD 23:59:59`), `limit` 50 e `sort=id_asc`. O cabeçalho é pobre. Cada pedido pede `GET /orders/{id}/complete`. A data sem offset entra no fuso da conta; `0000-00-00` é vazio. `"1"` liga pagamento e nota. `variant_id` e `dc_id` `"0"` são ausência. Dois dias em paralelo, quatro detalhes em paralelo, gravação em série. O teto local é 150 req/min, abaixo dos 180 da loja e dos 10 mil por dia. O dia completo substitui o intervalo de `ordered_at`. Detalhe faltando ou lista no teto de 2.000 páginas grava o que veio e deixa o intervalo no lugar. O ledger vai para `sync_ledger` com `platform = 'tray'`. Não cria `sync_jobs`.

UTM fica vazio. Cupom sai de `coupon.code` ou de `discount_coupon` no formato `codigo/valor`. Canal é `point_sale`. O catálogo (SKU, slug, imagem, categoria) já vem no `/complete`.

Conferência só de leitura contra a produção, em `mkt-sync/scripts/diff-tray-day.mjs`. O processo C# não abre o banco online.

- Comac, 4 dez 2026: 5 pedidos, 8 itens, 7 SKUs. Iguais ao online no id, status, descrição, canal, totais, cupom e itens.

## 10. Rodada de desempenho — 6 dez 2026

Nenhum teto documentado subiu e nenhum campo gravado mudou. O ganho vem de
desperdício eliminado e de estágios que passaram a se sobrepor.

**Fundação compartilhada (todas as plataformas)**

- `Core/Http/SyncHttp.cs`: `SocketsHttpHandler` único, com gzip/deflate/brotli,
  HTTP/2 em `RequestVersionOrLower`, pool com vida de 5 min e
  `MaxConnectionsPerServer` por plataforma (VTEX 512, as outras 32). O handler
  padrão do .NET não manda `Accept-Encoding`; o `fetch` do Node manda. Onde o TS
  baixava comprimido, o C# baixava cru.
- `Core/Threading/TaskMap.cs`: saiu de dentro do fetcher da VTEX, virou público e
  passou a usar `Parallel.ForEachAsync`. Preserva a ordem do índice — é isso que
  mantém o `Dedupe` de cada plataforma escolhendo as mesmas linhas.
- `Core/Limits/RateGate.cs`: token bucket com rajada, janela por minuto e AIMD.
  Libera o semáforo antes do `Task.Delay`, aceita `Retry-After` e os headers de
  saldo da Nuvemshop, e o fator adaptativo nunca passa de 1, então o teto
  documentado é limite superior absoluto.
- `Host/SyncCli.cs`: Ctrl-C cancela o run; o segundo mata. O token não desce para
  o caminho de escrita — o dia que já entrou na persistência termina.
- Histórico de cliente saiu do caminho crítico: `PersistAsync` recebe
  `syncCustomerHistory: false` no laço de dias e os seis CLIs chamam
  `SyncCustomerHistoryAsync` uma vez, no fim. A rotina é de escopo de conta e
  idempotente; antes um backfill de 365 dias a repetia 365 vezes atrás do gate
  de escrita.

**Páginas em paralelo, sempre sob o limitador**

| Plataforma | O que mudou |
|---|---|
| Tray | `paging.total` define a última página; as demais saem em paralelo (`PageConcurrency = 4`). `DetailConcurrency` subiu de 4 para 8 — quem manda continua sendo o balde de 150/min. Novo: contabilidade do orçamento diário, que para em 9 mil das 10 mil requisições da loja. |
| Uappi | `info.total` define os offsets; eles saem em paralelo (`PageConcurrency = 6`) a 120/min na lista e 60/min no detalhe. |
| Uoou | páginas 2..`pages` em paralelo dentro de 3/s. As taxonomias também, e a listagem externa passou a paginar — antes parava na página 1 e perdia taxons em silêncio. |
| Nuvemshop | o cursor `Link` continua sequencial, porque não dá para saber a próxima URL sem ter a anterior. Só o caminho por número de página adianta um lote de 4, dentro da rajada de 40. |

Em todos, uma página curta no meio encerra a leitura ali, como o laço sequencial
fazia, para que o total listado não mude.

**VTEX — os tetos ficaram iguais**

`PageSize = 100`, `PageLimit = 30`, `PageConcurrency = 8`, `DetailConcurrency = 22`,
`SkuConcurrency = 60`, `ProductLinkConcurrency = 32`: nenhum mudou. O ganho veio de:

- `VtexProductLinkCache`, espelhando o `VtexSkuCache`, vivo o run inteiro. Num
  backfill de 30 dias o mesmo `productId` era buscado 30 vezes.
- Pipeline: à medida que cada detalhe chega e passa pelo filtro de vitrine, seus
  SKUs e productIds já são pedidos, pelos mesmos portões. O passe determinístico
  que define o resultado continua idêntico; ele só encontra tudo em cache.
- A listagem deixou de clonar o `JsonDocument`: `IVtexTransport` ganhou uma
  leitura projetada, e da listagem só saem `orderId` e `paging.pages`.
- Um portão único para toda a recursão de divisão de janela. Antes cada ramo
  abria o seu e a profundidade multiplicava a concorrência real.
- `AccountTime.Zone` guarda o `TimeZoneInfo` num dicionário. Um dia de 1.300
  pedidos fazia milhares de `FindSystemTimeZoneById`.
- **Janela indivisível deixou de mentir.** Quando a janela de 1 s ainda estoura o
  limite de páginas, o dia volta como parcial no `sync_ledger` em vez de ser
  marcado como sucesso com um aviso no console.

**Shopify — paginado afinado, Bulk Operations fora de escopo**

- `extensions.cost` passou a ser lido em toda resposta de sucesso e alimenta um
  balde de pontos; o cliente espera saldo antes da próxima consulta em vez de
  descobrir o teto por erro.
- O `pageSize` volta a subir (+25%, teto no valor inicial) depois de três páginas
  sem estouro de custo. Antes só descia: um pedido grande no começo prendia o dia
  inteiro em páginas mínimas.
- O bloco de produto vinha duas vezes por item — em `variant.product` e em
  `lineItems.product`, cada um com `collections(first: 5)`. Ficou só o de topo. O
  mapper lê `variant.product ?? line.product`: a expressão é a mesma, o primeiro
  operando é que passa a ser nulo.
- **Pedido com mais de 50 itens deixou de ser truncado.** `lineItems.pageInfo` era
  pedido e nunca lido; agora o resto dos itens vem numa consulta complementar.

**Caminho de escrita**

- Pedidos e filhos numa transação só: acabou a janela em que um pedido existia
  sem item.
- O delete de filhos de GUIDs recém-criados saiu — por construção eles não têm
  filhos.
- `Sql.RetryAsync` passou a cobrir 1205 (lock wait timeout) e os transientes de
  conexão, além do deadlock 1213.
- `MinimumPoolSize` / `MaximumPoolSize` explícitos na connection string.
- Os **dois deletes de pedido continuam**. O plano previa remover o que filtra por
  `external_order_id` quando há faixa, mas eles não cobrem o mesmo conjunto: a
  data filtrada na plataforma nem sempre vira `ordered_at`, e um pedido com a
  mesma chave fora da janela só é apagado pelo segundo. A redundância custa um
  SELECT por dia; a duplicata custaria uma linha errada.
- `SyncLedgerStore` continua abrindo a própria conexão. Com o pool configurado,
  reaproveitar uma conexão de escrita não mede nada e mexeria nos seis CLIs.
- `persistGate` continua em **1**: a classificação novo/recorrente depende da
  ordem dos pedidos.

**Limpeza**

`ParseJson` da Uappi e da Uoou agora capturam `JsonException` — corpo malformado
virava seis retentativas. O `catch (AggregateException)` do fetcher da Tray era
código morto e saiu. As concorrências de dia da Uappi (3) e da Uoou (2) saíram
dos CLIs para os respectivos `*Rules`, com os mesmos valores.

**O que já foi conferido e o que falta**

`dotnet test` passa com 134 testes, com o MySQL local no ar (127.0.0.1:3307).

Conferido localmente: `EcommercePersistLocalTests` cria uma conta de teste no
banco local, grava o mesmo dia quatro vezes — duas passagens idênticas, uma com
faixa de replace e uma com o dia encolhido — e confere a contagem de pedidos,
itens e cupons a cada passagem. É o cenário em que um delete removido por engano
apareceria como duplicata, e é a conferência que a Fase 6 pedia. A conta de teste
é removida no fim; a linha de base das contas reais (1.312 VTEX, 4 Shopify, 38
Uappi, 35 Uoou, 5 Nuvemshop, 5 Tray; 5.552 itens e 243 cupons) segue intacta.

Pendente, porque depende de chamar as APIs das plataformas em produção: reproduzir
os sete dias conferidos com os scripts de `scripts/` e comparar o
`ecommerce_orders` local ignorando a coluna `id`, o backfill curto de 3 dias na
VTEX e o Ctrl-C no meio de um run. A coleta da Uappi, em particular, revoga o JWT
que o sync do Next usa em produção.

## 11. GA4 — coleta escrita, ainda sem dia real

Disparo manual, sem fila. Granularidade diária: o planner do Next não cria job horário de GA4, e a coluna `hour` fica `-1`. O dia corrente em UTC não entra.

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- ga4 --account ID --from YYYY-MM-DD --to YYYY-MM-DD
```

Cobre o que `src/lib/sync/ga4-sync.ts` grava num dia: `ga4_source_metrics`, `ga4_event_metrics`, `ga4_transactions` e `ga4_transaction_items`. Transações e itens só saem se a conta é `ecommerce`. Sem evento selecionado, o relatório de eventos não sai. O filtro de path/location vale só para stream web; stream de app passa inteiro. Campanha `(not set)` vira string vazia. `transactionId` e item `(not set)` não são gravados. Todo dia pedido é apagado e regravado, mesmo sem linha. O ledger vai para `sync_ledger` com `platform = 'ga4'`. Não cria `sync_jobs`. `ga4_product_event_daily` continua fora: o sync do Next também não a escreve. O backfill de `platform_kind` não roda.

A Data API agrupa em `(other)` o que não cabe na resposta e liga `dataLossFromOtherRow`. Paginar não recupera isso. O sync do Next grava o que veio. Aqui a resposta incompleta é descartada. Origem e eventos tentam um bloco de até 7 dias; se vier `(other)`, o bloco cai e cada dia é repartido. Transações e itens já nascem por dia e, com mais de um stream, por stream. Itens não pedem `sessionSourceMedium` nem `sessionCampaignName`: a tabela não guarda esses campos, e eles empurram o relatório para `(other)`. A repartição segue o script da Lojas Torra: canal e depois prefixo da dimensão de alta cardinalidade, mais o complemento fora de `0-9a-z`. Profundidade 12 e prefixo de 4. Esgotado isso, o dia falha. Não há gravação parcial com `(other)`.

Antes de gravar, a soma tem de fechar com o total do dia: sessões e sessões engajadas na origem, `eventCount` por evento, e a receita das transações menos `transactionId = (not set)`, com tolerância de 0,5% ou 1 unidade. `totalUsers` é gravado como veio e não entra na soma, porque usuário não soma entre origens. Duplicata da mesma transação e stream fica com a última linha.

O portão é de 8 requisições em voo, de 10 da propriedade. Página de 100 mil, parada em 250 mil. `returnPropertyQuota: true`. 429 e 5xx esperam e tentam de novo. Access token renovado em memória a cada 40 minutos, sem persistir. Enquanto um bloco grava, o próximo já pode estar sendo buscado. A gravação em si é uma por vez. Ctrl-C usa o `SyncCli`: o dia em gravação termina; o segundo mata.

Conferência só de leitura contra a produção, em `mkt-sync/scripts/diff-ga4-day.mjs`. O processo C# não abre o banco online. Ainda não rodou: a cota é a mesma da produção. Primeiro um dia fechado de conta pequena, em que a produção não tem `(other)`, linha a linha. Depois um dia de loja grande, a Lojas Torra, em que a repartição precisa rodar. Se o sync atual gravou `(other)` ou perdeu linha, o local pode ter mais pedidos; o diff mostra a diferença em vez de tratar a produção incompleta como gabarito.

`Ga4PersistLocalTests` grava o mesmo dia duas vezes numa conta de teste e depois encolhe o dia. A conta é removida no fim. A linha de base das lojas reais não foi tocada.

## 12. Google Ads — coleta escrita, ainda sem dia real

Disparo manual, sem fila. O dia corrente em UTC entra. O diário anda em blocos de 7 dias; o horário, um dia por bloco, porque `segments.hour` não combina com `ad_group_ad`.

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- google-ads --account ID --from YYYY-MM-DD --to YYYY-MM-DD [--granularity daily|hourly|both]
```

O padrão de `--granularity` é `both`. Cobre o que `src/lib/sync/adapters/google-ads.ts` grava num bloco: anúncio diário em `ad_group_ad`, campanha só quando o anúncio não a cobriu (Performance Max, Smart, App), conversões por ação (`PURCHASE` e `ADD_TO_CART` viram `funnel`), gasto da conta só para o aviso, e o horário somado a partir de `ad_group`. Moeda gravada: `BRL`. Quartil de vídeo só no anúncio diário. Dia sem linha não apaga o que já está. Linha fora do bloco, ou chunk do `searchStream` com erro, falha o bloco e não grava. O ledger `google_ads` só no diário; ontem continua `partial`. Horário não escreve ledger. Criativos entram no fim, em lotes de 120, e o texto não apaga `channelSubType`. O nome de campanha nas métricas é alinhado uma vez, no fim, só no MySQL local. Não cria `sync_jobs`.

As quatro consultas de um bloco saem juntas. Dois blocos podem estar em busca; a escrita é uma por vez, e o bloco seguinte já pode estar sendo buscado. Pico de 8 `searchStream` em voo. O diário termina antes do horário. Cada chamada conta 1 operação. O processo para em 2.000, abaixo das 15 mil do acesso Basic, que são as mesmas que o sync do Next usa. `RESOURCE_EXHAUSTED` cancela o que ainda não começou e termina a escrita que já entrou. O access token é renovado em memória e não é gravado: isso não gira o refresh token.

Conferência só de leitura contra a produção. O processo C# não abre o banco online. Ainda não rodou, de propósito. Primeiro um dia fechado, só `--granularity daily`, de uma conta pequena:

```bash
node mkt-sync/scripts/diff-google-ads-day.mjs --account ID --date YYYY-MM-DD
```

`GoogleAdsPersistLocalTests` grava o mesmo dia duas vezes, encolhe o dia, grava o horário sem apagar o diário e acrescenta o criativo sem perder `channelSubType`. A conta de teste é removida no fim. Em 6 dez 2026, `dotnet test mkt-sync/Mkt.Sync.sln` passou com 162 testes. Nenhum deles chama a API do Google Ads nem a Graph API do Meta.

## 13. Meta Ads — coleta escrita, ainda sem dia real

Disparo manual, sem fila. O padrão é só o diário. O horário entra com `--granularity hourly` ou `both`. No `both`, o diário termina antes.

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- meta --account ID --from YYYY-MM-DD --to YYYY-MM-DD [--granularity daily|hourly|both]
```

Cobre o que `src/lib/sync/adapters/meta-ads.ts` grava. O diário é insight de anúncio, em blocos de até 7 dias, com actions na mesma chamada, quartis de vídeo e ThruPlay quando há view ou quartil. Entidades vêm de `/?ids=` (campanha, conjunto e anúncio). Contas extras de `account_meta_ad_accounts` entram na mesma conexão, uma de cada vez. Moeda gravada: `BRL`. Compra é `omni_purchase`, com queda para `purchase` e para o pixel. Criativos (texto, imagem, preview) entram no fim e não desfazem o dia; se não fecham, o processo sai com erro. O nome de campanha nas métricas é alinhado uma vez, no fim. Não cria `sync_jobs`.

O dia só substitui `ad_metrics` e `ad_conversion_metrics` (`platform = 'meta'`) quando a paginação acabou, toda conta de anúncio voltou, o lote de entidades cobriu os ids (id apagado pela Meta conta como coberto) e o gasto do nível pedido fecha com o gasto da conta: diferença até `max(1% do gasto da conta, R$ 0,05)`. Se não fechar, a busca se repete sem o filtro `impressions > 0`. Se ainda não fechar, não grava. Dia validado com gasto zero apaga aquela granularidade. O ledger `meta` só no diário: coleta fechada com 2 dias ou mais fica `complete`; hoje e ontem ficam `partial`, porque a atribuição ainda se move. Página faltando, limite ou gasto aberto grava `error` e deixa as métricas como estavam.

"Please reduce the amount of data" não tira quartil. A consulta parte por campanha, depois por conjunto, e o último recurso é o relatório assíncrono (`POST /insights`, espera `Job Completed`, depois as páginas). Job que não completa não grava.

O ritmo é o header `X-Business-Use-Case-Usage`, com um teto local por cima (rajada 4, 2 req/s, 40/min; o fator nunca passa de 1). Em 60% o voo pesado cai para 1. Em 80%, ou com `estimated_time_to_regain_access`, não sai chamada nova até esse tempo mais 15 segundos. Códigos 4, 17, 32, 613 e 80004 repetem a mesma consulta, sem teto de tentativas, até voltar ou até o Ctrl-C. Token 190 e permissão param na hora. Dois blocos diários podem estar em busca; a escrita é uma por vez. Cursor da mesma consulta continua sequencial. Ctrl-C usa o `SyncCli`: o dia que já fechou termina de gravar; a espera de limite é cancelada e esse dia não entra como sucesso.

### Horário

Não é o diário com a hora preenchida. A Meta zera o gasto quando `actions` viajam na mesma chamada do breakdown, então cada dia sai em duas consultas, as duas no nível da campanha, um dia por bloco:

- entrega: impressões, cliques e gasto, com `hourly_stats_aggregated_by_advertiser_time_zone`
- conversões: `actions` e `action_values`, sem o filtro de impressões

A faixa `14:00:00 - 14:59:59` vira a hora 14. Faixa ilegível derruba o dia. Chave ausente depois que a segunda chamada concluiu é conversão zero. Se a segunda chamada falha, o dia horário não é substituído. O fechamento é o mesmo do diário: paginação inteira nas duas consultas, todas as contas de anúncio, campanha citada de volta no lote, e a soma das horas igual ao gasto da conta na mesma tolerância. Quartis, ThruPlay e criativo ficam no diário. A troca filtra `granularity = 'hourly'`, então o horário não apaga o diário. O horário não escreve ledger: nem sucesso nem falha mudam o `complete`, o `partial` ou o `error` do dia. É o mesmo recorte do sync do Next, em que só o diário marca o dia.

Conferência só de leitura contra a produção, em `mkt-sync/scripts/diff-meta-day.mjs`. O processo C# não abre o banco online. Ainda não rodou: a cota é a mesma da produção. Primeiro um dia fechado, só `--granularity daily`, de uma conta pequena:

```bash
node mkt-sync/scripts/diff-meta-day.mjs --account ID --date YYYY-MM-DD
```

`MetaPersistLocalTests` grava o mesmo dia duas vezes, encolhe o dia, apaga o dia validado vazio sem apagar a outra granularidade, grava o criativo e marca `error` no ledger sem apagar a métrica. A conta de teste é removida no fim. Nenhum teste chama `graph.facebook.com`.

## 14. TikTok Ads — coleta escrita, ainda sem dia real

Disparo manual, sem fila. O padrão é só o diário. O horário entra com `--granularity hourly` ou `both`. No `both`, o diário termina antes.

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- tiktok --account ID --from YYYY-MM-DD --to YYYY-MM-DD [--granularity daily|hourly|both]
```

Cobre o que `src/lib/sync/adapters/tiktok-ads.ts` grava, sem copiar a primeira página solta. O diário é relatório síncrono v1.3, `AUCTION_CAMPAIGN`, em blocos de até 7 dias, com `campaign_status = STATUS_ALL` para a campanha apagada não sumir do detalhe e ficar no gasto da conta. Conversão do pixel (`complete_payment`, `web_event_add_to_cart`, `initiate_checkout`) sai na mesma granularidade diária. Uma conta, um anunciante. Moeda: a de `advertiser/info`; se a chamada não trouxer, `BRL`. Entidades de campanha entram depois, em lotes de 100, e campanha que a API não devolve não segura o dia. O nome nas métricas é alinhado uma vez, no fim. Criativo de anúncio continua de fora. Não cria `sync_jobs`. GMV Max continua de fora: se o gasto dele impedir o fechamento, o dia fica `error`.

O dia só substitui `ad_metrics` e `ad_conversion_metrics` (`platform = 'tiktok'`) quando cada relatório paginou até `total_number`, o total não mudou no meio (uma nova tentativa, a segunda divergência derruba), não há `X-Tt-Ads-Throttle` de corte em 20 mil, a soma das linhas fecha com `total_metrics.spend` e com o gasto `AUCTION_ADVERTISER` do dia: diferença até `max(1% do gasto da conta, R$ 0,05)`. Chave repetida, linha fora do bloco ou hora ilegível não gravam. Dia validado com gasto zero apaga só aquela granularidade. O ledger `tiktok` só no diário: dois dias atrás ou mais fica `complete`; hoje e ontem ficam `partial`. Página faltando, limite ou gasto aberto grava `error` e deixa as métricas como estavam.

Corte de 20 mil ou código `40067` não aproveita a resposta. O bloco parte em dias, e o dia parte em lotes de até 100 `campaign_ids`. Lote que não volta não é somado. Uma campanha que ainda vem cortada derruba o dia.

O ritmo fica abaixo da cota Basic compartilhada com o Next: rajada 8, 8 req/s, 500/min. O fator nunca passa de 1. `40016` e `40100` esperam 5 minutos mais 15 segundos e repetem a mesma consulta. `40133` espera 60 segundos mais 15 segundos. Três esperas de 5 minutos seguidas de outro `40100` param o run, sem laço até a meia-noite UTC. `40002` não repete. `40001` e `40105` param na hora. `50000` e `50002` esperam e repetem. Dois blocos diários podem estar em busca; a escrita é uma por vez. A página 1 é sequencial; as outras saem em paralelo, no máximo 4 em voo. `query_mode=CHUNK` não é usado. Ctrl-C usa o `SyncCli`: o dia que já fechou termina de gravar; a espera de limite é cancelada e esse dia não entra como sucesso.

### Horário

Não regrava o funil diário. O adapter do Next pede conversão com `stat_time_day` mesmo no job horário. Aqui o horário grava entrega, vídeo e engajamento em `granularity = 'hourly'`, com `stat_time_hour` no formato `YYYY-MM-DD HH:00:00`. Hora ilegível derruba o dia. Não há hora 0 por omissão. A soma das horas fecha com o gasto do anunciante no dia. Conversão fica no diário (`hour = -1`). A troca filtra `granularity = 'hourly'`, então o horário não apaga o diário nem o funil. O horário não escreve ledger.

Conferência só de leitura contra a produção, em `mkt-sync/scripts/diff-tiktok-day.mjs`. O processo C# não abre o banco online. Ainda não rodou: a cota é a mesma da produção. Primeiro um dia fechado, só `--granularity daily`, de uma conta pequena:

```bash
node mkt-sync/scripts/diff-tiktok-day.mjs --account ID --date YYYY-MM-DD
```

`TikTokPersistLocalTests` grava o mesmo dia duas vezes, encolhe o dia, apaga o dia validado vazio sem apagar a outra granularidade e marca `error` no ledger sem apagar a métrica. A conta de teste é removida no fim. Nenhum teste chama `business-api.tiktok.com`.

## 15. RTB House — coleta escrita, ainda sem dia real

Disparo manual, sem fila. O padrão é só o diário. O horário entra com `--granularity hourly` ou `both`. No `both`, o diário termina antes.

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- rtb-house --account ID --from YYYY-MM-DD --to YYYY-MM-DD [--granularity daily|hourly|both]
```

Cobre o que `src/lib/sync/adapters/rtb-house-ads.ts` grava em `ad_metrics` e `ad_conversion_metrics` (`platform = 'rtb_house'`), sem copiar o fechamento falso. O `accountSpend` de lá é a soma das mesmas linhas. Aqui o total de controle é `summary-stats` com `groupBy=day`, `countConvention=ATTRIBUTED` e `utcOffsetHours=0`. O detalhe é `rtb-stats` com `day-subcampaign-creative` no diário e `hour-subcampaign-creative` no horário. A lista `GET /conversions` não entra: ela não traz subcampanha, e o valor do pedido da loja não substitui o da RTB. A conversão gravada é a do stats que fechou, `purchase` / `rtb_house` / `primary`, no grão da campanha (e da hora, no horário).

O advertiser principal sai de `accounts.rtb_house_advertiser_hash`. Os extras saem de `account_rtb_house_advertisers`, na mesma `rtb_house_connections`. A senha é decifrada e não é gravada de volta. Antes de qualquer stats, `GET /advertisers/{hash}` traz a moeda. Moeda ausente, que não seja três letras, ou diferente entre advertisers da mesma loja, encerra o comando. A moeda gravada é a do advertiser. Campanhas e criativos são lidos uma vez, antes da primeira escrita, com `excludeArchived=false` e `activeOnly=false`. `ACTIVE` e `READY` viram `active`; `PAUSED` e `NEW` viram `paused`. O `advertiserHash` fica no `platform_data`. O id do advertiser principal continua cru. O extra ganha o prefixo `{hash}:`. Se o id não cabe em `VARCHAR(80)`, o advertiser falha; o prefixo não é descartado.

O dia desse advertiser só está fechado quando impressões, cliques e `conversionsCount` são iguais aos do summary, e custo e `conversionsValue` diferem no máximo `max(1% do summary, 0,05)`. Linha fora do bloco, chave repetida, subcampanha ausente com número, ou hora fora de 0–23 derrubam o dia. Não existe hora 0 por omissão. Linha sem criativo entra só no rollup da campanha. Se a API recusar o `groupBy` com criativo, o bloco parte por `subcampaigns={hash}`, no mesmo `groupBy`. Recusa de novo não grava. Não há queda para o diário no lugar do horário.

Um dia da loja só substitui `ad_metrics` e `ad_conversion_metrics` daquela granularidade depois que todos os advertisers fecharam. A troca é uma transação. Dia validado com gasto zero também apaga. A outra granularidade fica. Advertiser que não fechou segura o dia inteiro. O ledger `rtb_house` só no diário: dois dias atrás ou mais fica `complete`; hoje e ontem ficam `partial`. Falha grava `error` e deixa as métricas como estavam. O horário não escreve ledger.

O diário pede blocos de até 7 dias UTC. Se o detalhe não trouxer um dia que o summary diz ter número, o bloco cai para um dia. O horário é um dia por bloco. Uma chamada de stats por vez; a escrita é uma por vez, e o bloco seguinte já pode estar sendo buscado. Rajada 2 e 20 req/min, metade das 40/min do Next, no mesmo login. `429` espera a janela de `X-Resource-Usage` mais 15 segundos e repete a mesma consulta. Três `429` seguidos param o run. `401` e `403` param na hora. `5xx` espera e repete, no máximo quatro vezes. Combinação de `groupBy` recusada não entra nesse retry. Ctrl-C usa o `SyncCli`: o dia que já fechou termina de gravar.

Conferência só de leitura contra a produção, em `mkt-sync/scripts/diff-rtb-house-day.mjs`. O processo C# não abre o banco online. Ainda não rodou: a cota é a mesma da produção. Primeiro um dia fechado, só `--granularity daily`, de uma conta pequena:

```bash
node mkt-sync/scripts/diff-rtb-house-day.mjs --account ID --date YYYY-MM-DD
```

`RtbHousePersistLocalTests` grava o mesmo dia duas vezes, encolhe o dia, apaga o dia validado vazio sem apagar a outra granularidade e marca `error` no ledger sem apagar a métrica. A conta de teste é removida no fim. Nenhum teste chama `api.panel.rtbhouse.com`.

## 16. Apple Ads — coleta escrita, ainda sem dia real

Disparo manual, sem fila. O padrão é só o diário. O horário entra com `--granularity hourly` ou `both`. No `both`, o diário termina antes.

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- apple-ads --account ID --from YYYY-MM-DD --to YYYY-MM-DD [--granularity daily|hourly|both]
```

Cobre o que `src/lib/sync/adapters/apple-ads.ts` grava em `ad_metrics` (`platform = 'apple_ads'`), sem copiar o fechamento que soma as próprias linhas. Uma loja, uma ad account. O id da campanha é o `metadata.id` numérico, sem prefixo. Toque vira clique. `tapInstalls` vira conversão. `conversion_value` fica zero. `viewInstalls` e `totalInstalls` não entram. O gasto é o `localSpend` na moeda da ad account. O fator `apple_ads_currency_factor` não entra na escrita. Não há linha em `ad_conversion_metrics`; a troca apaga conversão antiga dessa fatia.

A família vem de `apple_ads_report_family`: `apps` em `/reports/apps/campaigns/query`, `brands` em `/reports/business-brands/campaigns/query`, `both` nas duas. O bloco pede o detalhe com `DAILY` ou `HOURLY` e, em outra chamada, o mesmo intervalo sem `granularity`. Os dois usam `timeZone: ORTZ` e não usam `groupBy`. O dia da loja só substitui `ad_metrics` daquela granularidade quando, em toda família, `pagination.totalCount` fecha com as linhas lidas, impressões, toques e `tapInstalls` são inteiros e iguais, e o gasto difere no máximo `max(1% do controle, 0,05)`. A soma de `granularMetrics` também fecha com o `totalMetrics` da mesma linha. Id repetido, `metadata.id` divergente de `campaignId`, moeda diferente da conta, linha `other` com número, data fora do bloco ou hora ilegível não gravam. Não existe hora 0 por omissão. Linha só com instalação por toque permanece. Família que não fecha segura o dia inteiro.

Antes da primeira escrita, `POST /campaigns/query` vai até página vazia, e de novo com `deleted EQUALS true`. A lista não tem `totalCount`; página que não esvazia antes de 50 impede a escrita. Campanha apagada cujo período cruza a janela e não apareceu no relatório da conta ganha uma consulta filtrada por `id`. `result` vazio é zero. Se vier número, entra no detalhe e no controle. Não há uma chamada por campanha ativa.

O diário pede blocos de até 7 dias ORTZ e grava `hour = -1` nessa data, sem rebase. Se o bloco não fecha, cai para um dia. O horário é um dia por bloco. Com fusos diferentes, a busca cobre D−1, D e D+1 em ORTZ, cada um contra o próprio controle, e só então rebaseia para `accounts.timezone`. Hora inválida ou ambígua derruba o dia. A soma gravada depois do rebase não precisa bater com a linha diária do mesmo `YYYY-MM-DD`. Não há queda do horário para o diário. Fora de 90 dias no diário, ou de 365 no horário, o comando recusa e não preenche zero.

Dia validado com gasto zero também apaga. A outra granularidade fica. O ledger `apple_ads` só no diário: hoje e ontem no fuso `apple_ads_timezone` ficam `partial`; dois dias atrás ou mais ficam `complete`. Falha grava `error` e deixa a métrica como estava. O horário não escreve ledger.

Dois blocos podem estar em busca. Dentro do bloco as famílias e o par detalhe/controle são sequenciais. A página 1 é sequencial; as seguintes saem em paralelo, no máximo 2, e só depois do `totalCount`. A escrita é uma por vez. Rajada 2 e 20 req/min. `RateLimit-Remaining` abaixo de 5 espera o reset. `429` espera `Retry-After`, ou o reset, mais 15 segundos, e repete a mesma consulta. Espera pedida acima de 2 minutos, ou três `429` seguidos, param o run. `401` renova o JWT uma vez. `403` para na hora. `400` não repete. `5xx` espera e repete, no máximo quatro vezes. Ctrl-C usa o `SyncCli`: o dia que já fechou termina de gravar.

Conferência só de leitura contra a produção, em `mkt-sync/scripts/diff-apple-ads-day.mjs`. O processo C# não abre o banco online. Ainda não rodou: a cota é a mesma da produção. Primeiro um dia fechado, só `--granularity daily`, de uma conta pequena:

```bash
node mkt-sync/scripts/diff-apple-ads-day.mjs --account ID --date YYYY-MM-DD
```

`AppleAdsPersistLocalTests` grava o mesmo dia duas vezes, encolhe o dia, apaga o dia validado vazio sem apagar a outra granularidade, apaga conversão antiga sem inserir outra e marca `error` no ledger sem apagar a métrica. A conta de teste é removida no fim. Nenhum teste chama `api.ads.apple.com` nem `appleid.apple.com`.

## 17. Pinterest Ads — coleta escrita, ainda sem dia real

Disparo manual, sem fila. O padrão é só o diário. O horário entra com `--granularity hourly` ou `both`. No `both`, o diário termina antes.

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- pinterest --account ID --from YYYY-MM-DD --to YYYY-MM-DD [--granularity daily|hourly|both]
```

Cobre o que `src/lib/sync/adapters/pinterest-ads.ts` grava em campanha, com o dia fechado. O diário anda em blocos de até 7 dias. A lista percorre `ACTIVE`, `PAUSED` e `ARCHIVED` até o `bookmark` acabar. O total da conta, as métricas e as conversões saem juntos, em lotes de até 250 campanhas, com no máximo 4 analytics em voo. Dois blocos podem estar em busca. A escrita é uma por vez. O access token de `pinterest_connections` não é renovado.

O fuso é o `time_zone` da conta de anúncio. Se vier vazio, o relatório fica em UTC. O `timezone` do dashboard só entra no log. A atribuição vai explícita em todas as chamadas: clique 30, engajamento 30, visualização 1, `TIME_OF_AD_ACTION`. O gasto é `SPEND_IN_MICRO_DOLLAR` dividido por 1.000.000, na moeda da conta. Moeda ausente ou inválida encerra o comando sem gravar.

O dia só substitui `ad_metrics` e `ad_conversion_metrics` (`platform = 'pinterest'`) quando a soma das campanhas cabe em `max(1% do gasto da conta, 0,05)` e impressões e cliques batem exatamente. Dia que não fecha é buscado de novo, sozinho, com a lista refeita. Se continuar aberto, o ledger diário fica `error` e as métricas permanecem. Os outros dias do bloco, se fecharam, são gravados. Linha fora do período ou hora ilegível derruba o bloco. Dia validado com gasto zero apaga só aquela granularidade. Lista vazia com gasto na conta não grava. O ledger só no diário: dois dias atrás ou mais, no calendário do fuso do relatório, fica `complete`; hoje e ontem ficam `partial`.

O ritmo local é rajada 4, 4 req/s e 200/min. O fator não passa de 1. `429` espera o `Retry-After` mais 15 segundos. Sem o header, a espera dobra a partir de 2 segundos, com teto de 60. O terceiro `429` seguido para o run. `401` e `403` param na hora. Se um dia sozinho recusar o volume, entra o relatório assíncrono; job que não termina não grava. O nome da campanha é alinhado uma vez, no fim. Criativo, anúncio e catálogo ficam de fora. Não cria `sync_jobs`.

### Horário

A API só entrega `HOUR` até 8 dias antes de hoje em UTC. Dia fora dessa janela é pulado: não apaga o que está e não marca erro. Cada pedido é um dia. As colunas são só entrega. Conversão fica no diário. A soma das horas fecha com o total `DAY` da conta. Hora ilegível derruba o dia. Hora ausente não é preenchida com zero. A troca filtra `granularity = 'hourly'`. O horário não escreve ledger.

O histórico no fuso da conta pode levar um a dois meses para completar na API, e o faturamento continua em UTC. O fechamento garante que campanhas e total da conta contam a mesma coisa.

Conferência só de leitura contra a produção, em `mkt-sync/scripts/diff-pinterest-day.mjs`. O processo C# não abre o banco online. Ainda não rodou: a cota é a mesma da produção. Primeiro um dia fechado, só `--granularity daily`, de uma conta pequena:

```bash
node mkt-sync/scripts/diff-pinterest-day.mjs --account ID --date YYYY-MM-DD
```

`PinterestPersistLocalTests` grava o mesmo dia duas vezes, encolhe o dia, apaga o dia validado vazio sem apagar a outra granularidade e marca `error` no ledger sem apagar a métrica. A conta de teste é removida no fim. Nenhum teste chama `api.pinterest.com`.

## 18. AppsFlyer — coleta escrita, ainda sem dia real

Disparo manual, sem fila. Não há horário: o planner do Next não cria job horário desta plataforma.

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- appsflyer --account ID --from YYYY-MM-DD --to YYYY-MM-DD [--metrics-only]
```

Cobre o que `src/lib/sync/appsflyer-sync.ts` grava em `appsflyer_daily_metrics`, `appsflyer_purchases` e `appsflyer_raw_pulls`. Nada entra em `ad_metrics`. O casamento de campanha e o `appsflyer_channel_rules` continuam na leitura do Next. Não cria `sync_jobs`. O token V2 é lido e não é gravado de volta. Sem token, conexão em `error` ou sem app, o comando para antes da primeira chamada.

A Master API v4 pede `groupings=install_time,pid,c,af_c_id` e, na mesma hora, um controle só com `install_time`. Os dois usam o mesmo modo de KPI. Activity ganha do LTV quando o cabeçalho veio, inclusive zerado. Um 400 só troca o modo se o corpo citar o KPI recusado: primeiro sai activity, depois o contador do evento. Outro 400 derruba o bloco. O bloco é de até 7 dias. Se não fecha, cai para um dia. Um app que não fecha segura o dia inteiro da loja. Contadores fecham com diferença de até 0,001 antes do arredondamento. Custo e receita fecham até `max(1% do controle, 0,05)`. Linha sem data num bloco de vários dias impede o fechamento. Dia validado com zero apaga as métricas dos apps ligados. Outro dia fica.

O raw só roda em hoje e ontem, no fuso da conta. São três relatórios, um por vez: `in_app_events_report`, `organic_in_app_events_report` e `in-app-events-retarget` com `reattr=true`. `maximum_rows` é 1 milhão. Se a resposta tiver essa quantidade de linhas, se o CSV terminar com aspas abertas ou se o corpo for JSON, as compras daquele app e dia ficam como estavam e o carimbo não atualiza. Com os três relatórios fechados, a troca é uma transação: apaga e reinsere. A mesma chave aceita num relatório e recusada noutro permanece. A janela da Apple Ads continua a do Next: clique 7 dias, view 1 dia, reatribuição 90; reengajamento permanece; as outras mídias ficam com o que a AppsFlyer atribuiu. O pedido casa com `external_order_id` e, se não houver, com um único `order_number` da mesma conta. Número repetido não liga. Os três carimbos com menos de 20 horas pulam o download e não trocam a compra; o casamento local ainda roda. `--metrics-only` não chama o raw.

Dois blocos podem estar em busca. Dentro do bloco, os apps andam juntos e o par detalhe/controle sai em paralelo. A escrita é uma por vez. O raw é serial. Rajada 2 e 10 req/min. O fator não passa de 1. `429` espera `Retry-After` ou 60 segundos, mais 15, e repete a mesma chamada. Três `429` seguidos param o run. A mensagem de limite diário não repete: o raw para, a métrica já fechada fica, o ledger fica `partial`. `401` e `403` param na hora. `5xx` tenta no máximo quatro vezes. Ctrl-C usa o `SyncCli`: o dia que já fechou termina de gravar.

O ledger `appsflyer` marca `complete` dois dias atrás ou mais, no fuso da conta, quando a Master fechou. Hoje e ontem ficam `partial`. Master aberta grava `error` e não apaga. Raw cortado ou em cota deixa a métrica e marca `partial`, com o motivo.

Conferência só de leitura contra a produção, em `mkt-sync/scripts/diff-appsflyer-day.mjs`. O processo C# não abre o banco online. Ainda não rodou: a cota de raw é a mesma da produção. Primeiro um dia fechado, com `--metrics-only`, de uma conta pequena:

```bash
node mkt-sync/scripts/diff-appsflyer-day.mjs --account ID --date YYYY-MM-DD
```

`AppsFlyerPersistLocalTests` grava o mesmo dia duas vezes, encolhe o dia, apaga o dia validado vazio sem apagar o outro, marca `error` no ledger sem apagar a métrica, liga o pedido pelo id externo e deixa solto o número que aparece em dois pedidos. A conta de teste é removida no fim. Nenhum teste chama `hq1.appsflyer.com`. O MySQL local não tinha as tabelas; a migration de 27 nov foi aplicada nele, e a coluna `appsflyer_channel_rules` entrou sem o UPDATE de canal da Lojas Torra.

## 19. Microsoft Ads — coleta escrita, ainda sem dia real

Disparo manual, sem fila. O padrão é só o diário. O horário entra com `--granularity hourly` ou `both`. No `both`, o diário termina antes.

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- microsoft-ads --account ID --from YYYY-MM-DD --to YYYY-MM-DD [--granularity daily|hourly|both]
```

Cobre o que `src/lib/sync/adapters/microsoft-ads.ts` grava. O diário pede campanha, grupo, anúncio e metas (`GoalsAndFunnels`), mais um `CampaignPerformanceReport` com `Aggregation=Summary`. O `ReportTimeZone` do diário fica nulo, como no Next, para o dia bater com o que já está em produção. O horário pede só a campanha com `Aggregation=Hourly` e o summary no mesmo fuso. O fuso IANA da conta vira o enum da API; fora do mapa, `Brasilia`. Grupo, anúncio e metas não entram no horário. O bloco diário é de até 7 dias. O horário é um dia. Se o bloco não fecha, cai para um dia.

O relatório é SOAP v13: submit, poll a cada 5 segundos (no máximo 60) e download do ZIP. URL vazia é relatório sem linhas. `&amp;` na URL é decodificado antes do GET. Dois blocos podem estar em busca. Dentro do bloco, no máximo dois relatórios em geração. A escrita é uma por vez. Rajada 2, 1 req/s e 40/min. O fator não passa de 1. HTTP 429 e SOAP `117` esperam e repetem a mesma chamada; três seguidos param o run. `401` renova o access token uma vez, em memória. O segundo, ou falha de developer token, para na hora. `5xx` tenta no máximo quatro vezes. `Status=Error` ou poll esgotado não grava. Ctrl-C usa o `SyncCli`: o dia que já fechou termina de gravar.

O dia só substitui `ad_metrics` e `ad_conversion_metrics` (`platform = 'microsoft_ads'`) quando o summary e a soma das campanhas batem em gasto, impressões e cliques: diferença de gasto até `max(1% do summary, R$ 0,05)` e 1% nas contagens. Hora ou data ilegível, com linha no relatório, deixa o dia como estava. Meta com `AllConversions` zero não entra. A ação é o nome do Goal, senão o GoalId. Dia validado com zero apaga só aquela granularidade. O horário não apaga o diário e não escreve ledger. O ledger `microsoft_ads` só no diário: dois dias atrás ou mais, no fuso da conta, fica `complete`; hoje e ontem ficam `partial`. Falha grava `error` e não apaga a métrica.

Conferência só de leitura contra a produção, em `mkt-sync/scripts/diff-microsoft-ads-day.mjs`. O processo C# não abre o banco online. Ainda não rodou: a cota é a mesma da produção. Primeiro um dia fechado, só `--granularity daily`, de uma conta pequena:

```bash
node mkt-sync/scripts/diff-microsoft-ads-day.mjs --account ID --date YYYY-MM-DD
```

`MicrosoftAdsPersistLocalTests` grava o mesmo dia duas vezes, encolhe o dia, apaga o dia validado vazio sem apagar a outra granularidade, grava o pai do grupo e marca `error` no ledger sem apagar a métrica. A conta de teste é removida no fim. Nenhum teste chama `bingads.microsoft.com`.

## 20. OpenAI Ads — coleta escrita, ainda sem dia real

Disparo manual, sem fila. O padrão é só o diário. O horário entra com `--granularity hourly` ou `both`. No `both`, o diário termina antes.

```bash
dotnet run --project mkt-sync/src/Mkt.Sync.Host -- openai-ads --account ID --from YYYY-MM-DD --to YYYY-MM-DD [--granularity daily|hourly|both]
```

Cobre o que `src/lib/sync/adapters/openai-ads.ts` grava em campanha, com o dia fechado contra outro request. O `accountSpend` de lá é a soma das mesmas linhas. Aqui o controle é `GET /ad_account/insights` com `aggregation_level=ad_account`, na mesma granularidade e no mesmo `date_range`. O detalhe pede `aggregation_level=ad` e rola para a campanha. O diário anda em blocos de até 7 dias. O horário é um dia. Se o bloco não parseia, cai para um dia.

Uma loja, uma ad account. A key de `openai_connections.api_key` é lida e não é gravada de volta. `GET /ad_account` tem de devolver o mesmo id de `accounts.openai_ad_account_id`. Moeda da conexão; se vier vazia, `currency_code` da conta na API. Ausente ou inválida encerra sem gravar. Não há default `USD`.

O gasto é o `spend`. No diário, a venda é `order_created_attributed_sales` (com queda para os campos legados). Impressões e cliques batem exatamente com a conta. Gasto e vendas fecham até `max(1% do controle, 0,05)`. `link_clicks` recebe os cliques. Hora do diário: `-1`. Entidades de campanha, grupo e anúncio só das que aparecem na janela. `deleted` vira `removed`. A conversão sai de `POST /conversions/insights`, no diário, evento `order_created` (também `purchase` e `conversion`), fonte `openai_ads`, categoria `primary`. Valor zerado de compra entra da venda do insight. `403` e `404` nesse endpoint deixam a conversão de fora e o dia de entrega ainda fecha. `400` com `entity_ids` tenta uma vez sem ids; o segundo `400` também deixa a conversão de fora.

Dia que não fecha é buscado de novo, sozinho. Se continuar aberto, o ledger diário fica `error` e as métricas permanecem. Os outros dias do bloco, se fecharam, são gravados. Dia validado com zero apaga só aquela granularidade. A outra fica. Cursor com `has_more` e sem `last_id` não grava. O ledger `openai_ads` só no diário: dois dias atrás ou mais, no fuso da conexão (senão o da conta), fica `complete`; hoje e ontem ficam `partial`. O nome da campanha é alinhado uma vez, no fim. Criativo fica de fora. Não cria `sync_jobs`.

O ritmo local é rajada 4, 4 req/s e 240/min. O fator não passa de 1. Dois blocos podem estar em busca. Detalhe e controle saem juntos. As páginas do cursor continuam em série. As três listas saem juntas, uma vez, antes da primeira escrita. A escrita é uma por vez. `429` espera o `Retry-After` mais 15 segundos. O terceiro `429` seguido para o run. `401` para na hora. `403` em insight ou conta para na hora. Outro `400` de insight não repete. `5xx` tenta no máximo quatro vezes. Ctrl-C usa o `SyncCli`: o dia que já fechou termina de gravar.

### Horário

A API rejeita `order_created_attributed_sales` no hourly. O horário pede só entrega. A soma das horas fecha com o controle `ad_account` horário. Hora ilegível, ou hora ausente tratada como zero, derruba o dia. Hora explícita zero permanece. Não há queda para o diário. Conversão fica no diário. A troca filtra `granularity = 'hourly'`. O horário não escreve ledger.

`dotnet test` passou com 257 testes em 7 dez 2026 e não chamou `api.ads.openai.com`.

Conferência só de leitura contra a produção, em `mkt-sync/scripts/diff-openai-ads-day.mjs`. O processo C# não abre o banco online. Ainda não rodou: a cota é a mesma da produção. Primeiro um dia fechado, só `--granularity daily`, de uma conta pequena:

```bash
node mkt-sync/scripts/diff-openai-ads-day.mjs --account ID --date YYYY-MM-DD
```

`OpenAiAdsPersistLocalTests` grava o mesmo dia duas vezes, encolhe o dia, apaga o dia validado vazio sem apagar a outra granularidade e marca `error` no ledger sem apagar a métrica. A conta de teste é removida no fim. Nenhum teste chama `api.ads.openai.com`.

## A chave de posse — 8 dez 2026

Produção continua inteira no Next. Quem é o dono da coleta passou a morar numa
linha só, `sync_control` (`owner` = `next` | `worker`), lida pelos dois motores.
Virar é um UPDATE; voltar é o mesmo UPDATE ao contrário. Nenhum deploy nos dois
sentidos, e a rede de segurança de hoje continua: se o worker cair, o lock
`dispatcher` vence em ≤60 s e o pump da Vercel reassume sozinho.

| `owner` | Pump do Next | Dispatcher do worker |
|---|---|---|
| `next` | despacha (dono) | ocioso |
| `worker` | só assume se o lock `dispatcher` estiver vencido | despacha |

Lado Next: `src/lib/sync/sync-control.ts` lê a linha com cache de 10 s e cai para
a variável `SYNC_RUNNER` quando a tabela ainda não existe — com a linha em
`next`, `syncRunnerMode()` devolve o mesmo de sempre. O `runDispatcher` confere a
chave junto com a renovação do lock: virar no meio do pump faz ele parar de
pegar, drenar e soltar o lock em ~15 s, em vez de esperar os ~12 min do orçamento.

Lado worker: `SyncOwners.Parse` (Core) concede a posse só no literal `worker` —
tabela ausente, linha ausente ou valor torto deixam o Next como dono, a mesma
regra dos dois lados. `SyncControlStore` lê a linha; `SyncControlReader` relê a
cada 15 s e registra a virada. O `DispatcherWorker` passou a registrar em que
estado subiu e continua sem tocar na fila.

Migrações aditivas aplicadas no MySQL local, nenhuma lida pelo Next:
`20261208100000_sync_control` e `20261208120000_sync_day_evidence` — esta cria
`sync_day_evidence` e `sync_planner_state`, acrescenta `created_at` a
`ad_metrics` e a `ad_conversion_metrics`, `source` a `sync_ledger`,
`failure_kind`/`error_code` a `sync_jobs` e o índice `sync_jobs_purge_idx`.
`created_at` nasce sem DEFAULT de propósito: medido numa tabela de rascunho, um
`DEFAULT CURRENT_TIMESTAMP(3)` com `ALGORITHM=INSTANT` carimba todo o histórico
com a hora da própria migration, e a forma com `SET DEFAULT (now(3))` vira
divergência permanente para o Prisma. A coluna é preenchida pelo caminho de
escrita, com o mesmo instante de `sync_day_evidence.written_at`.

`node mkt-sync/scripts/seed-day-evidence.mjs --dry-run` conta o que falta e
`--confirm` semeia, em lotes mensais e com `INSERT IGNORE`: todo dia que o motor
TS já sincronizou nasce `legacy`, dia em `error` nasce `failed`. É idempotente e
precisa rodar de novo na véspera da troca, senão o painel diria "nunca
sincronizado" para o que o Next sincronizou nesse meio-tempo.

Falta a produção: `npm run db:drift`, o `SHOW CREATE TABLE` das tabelas de
escrita, a busca por duplicata e o portão da Apple Ads (etapa 0 do plano), antes
de aplicar as duas migrations lá.

## Fundação de integridade — 8 dez 2026

Escrita, testada contra o MySQL local, e **ligada às 16 plataformas**.

`Core/Integrity/DaySettle.cs` responde quando o dia para de se mexer: fim do dia
no fuso da conta mais o prazo da plataforma (Meta 192 h pela janela de 7 dias por
clique, Google Ads 96 h, TikTok/Pinterest/GA4 72 h, RTB/Apple/Microsoft/OpenAI/
AppsFlyer 48 h, loja 36 h). Plataforma sem prazo lança, de propósito: um default
silencioso daria a ela um prazo errado para sempre.

`DayState` tem seis estados — `legacy`, `open`, `closed`, `diverged`, `failed`,
`skipped` — e projeta em `sync_ledger` o vocabulário que o Next já lê
(`partial`/`complete`/`error`). `legacy` e `skipped` não projetam: reescrever uma
linha legacy reabriria anos de histórico no dia da troca. Só o diário projeta,
porque `sync_ledger` não tem granularidade.

`DayEvidence.ForWrite` resolve o estado pelos fatos, nesta ordem: motivo dado
pelo coletor, controle que não fecha, lookup degradado, enriquecimento perdido;
e só então o prazo decide entre `open` e `closed`. **Nenhum relógio promove um
dia**: não existe caminho de `open` para `closed` que não passe por uma coleta
nova. É a diferença em relação às dez `CompletionStatus` de calendário, que
diziam `complete` só porque o dia envelheceu.

`Persistence/Integrity/DayEvidenceStore.UpsertInTransactionAsync` entra na mesma
transação que gravou o dado, e `SyncLedgerStore.ProjectInTransactionAsync` logo
depois. Evidência que falha derruba a transação e o dia não é gravado — "falha de
ledger engolida" deixa de existir por construção. Falha e skip usam conexão
própria, porque aí não existe transação de dado, e não apagam o que já estava:
`written_at`, as contagens e o controle continuam valendo para a coleta anterior.

### Ligado: as 16 plataformas

Toda escrita de dia passa pela evidência. `<Plat>DayStore.ReplaceAsync` recebe a
`DayEvidence`, recusa evidência de outro dia ou de outro recorte, carimba
`created_at` em cada linha de `ad_metrics` e `ad_conversion_metrics` com o mesmo
instante do `written_at`, e grava evidência e projeção do ledger dentro da
transação que já existia. Nenhum CLI chama mais `MarkStatusAsync` nem
`MarkSucceededAsync` — essa última foi apagada (etapa 4g): era ela que aplicava a
regra da VTEX a qualquer plataforma e dava `complete` ao GA4 um dia cedo.

O controle do dia — o número da própria plataforma contra o que foi gravado —
deixou de ser um `bool` descartado e vai para a evidência:

| Plataforma | Controle | Por dia? |
|---|---|---|
| Meta | `insights:account_spend` | sim |
| TikTok | `report:advertiser_spend` | sim |
| Pinterest | `analytics:ad_account` (gasto, impressões, cliques) | sim |
| OpenAI Ads | `insights:account` (gasto, impressões, cliques) | sim |
| RTB House | `stats:summary`, somado pelos advertisers da conta | sim |
| Google Ads | `gaql:customer.cost_micros` | sim, **depois da etapa 4a** |
| Microsoft Ads | `report:summary` | só quando o bloco tem um dia |
| Apple Ads, GA4, AppsFlyer, as 6 lojas | nenhum que a API publique | — |

Dia que fecha sem ter contra o quê conferir fica `closed` com
`reason_code = 'no_control'`. "Confiável" não quer dizer a mesma coisa num dia
conferido e num dia que ninguém conferiu, e o painel vai poder mostrar isso.

**Etapa 4a, junto:** a consulta de gasto do Google Ads passou a trazer
`segments.date`. Antes o controle vinha somado pelo bloco de 7 dias, e um dia a
mais compensava outro a menos — o bloco fechava com os dois errados. Agora cada
dia fecha sozinho, o dia que não fecha **não é gravado** (era só um aviso no
stderr), e os dois DELETEs de `GoogleAdsDayStore` ficaram incondicionais: quando
eram condicionais, um dia cuja consulta de conversões voltava vazia guardava as
conversões da coleta anterior ao lado das métricas da nova e commitava como
sucesso.

**Etapa 4e, junto:** `Ga4DayStore` passou a apagar também
`ga4_product_event_daily`, o cache materializado de `src/lib/product-study-ga4.ts`.
Sem isso, regravar um dia GA4 deixava o estudo de produto preso nos números
velhos — duas telas do mesmo painel afirmando coisas diferentes sobre o mesmo
dia. **O mesmo defeito continua no motor TS.**

Nas 6 lojas, `EcommerceOrderStore.PersistAsync` recebe a evidência e a grava na
mesma transação dos pedidos e dos filhos. A listagem interrompida no teto de
páginas, que antes virava `MarkPartialAsync`, agora é
`DivergenceCode = "incomplete_listing"`, e a VTEX usa
`"vtex_incomplete_day"` para pedido sem detalhe e janela truncada. Na AppsFlyer,
o dia parcial vira `diverged` por `DayEvidenceStore.MarkDivergedAsync`, que
mantém o que já estava gravado e pede releitura imediata.

Uma consequência a registrar: o `complete` das lojas chega mais tarde. A regra
antiga (`AccountTime.VtexCompletionStatus`) dava `complete` em D+1 00:10 UTC; o
`DaySettle` das lojas espera 36 h depois do fim do dia no fuso da conta. É mais
conservador de propósito, e vale só depois da troca.

Cada `*PersistLocalTests` prova, contra o MySQL local, que nenhuma fatia de
`ad_metrics` existe sem evidência, que nenhuma linha fica com `created_at` nulo,
que o dia antigo fecha em `closed` e projeta `complete`, e que evidência de outro
recorte é recusada no caminho de escrita. Esses testes passaram a correr um de
cada vez (`[Collection("persist-local")]`): eles dividem um banco com poucas
linhas, e ali o DELETE da fatia de uma conta varre a página inteira do índice —
inclusive as linhas das outras contas de teste — e as escritas travavam uma na
outra. Em produção a tabela é grande, a fatia de cada conta cai numa faixa só
dela, e a fila nunca roda duas coletas da mesma conta, plataforma e dia juntas.

## Próxima etapa

Duas trilhas, em paralelo.

Conferência: a GA4, o Google Ads, o Meta, o TikTok, a RTB House, a Apple Ads, o Pinterest, a AppsFlyer, o Microsoft Ads e o OpenAI Ads num dia real, com os diffs, no mesmo casco: disparo manual, gravação só no MySQL local. A primeira passagem de cada anúncio é um dia fechado, só diário. A da AppsFlyer usa `--metrics-only`. Não bloqueia o motor; bloqueia a troca.

Motor: o que falta das correções pontuais (etapa 4b `Sql.Cut` em coluna de unique, 4c retry do canal da VTEX, 4d lookups de SKU que hoje somem num `catch`, 4f Ctrl-C sem evidência), o refactor `ISyncPlatform`, e então fila, planner e dispatcher — o que o `AGENDAMENTO.md` descreve, menos o flip de quatro passos, que a chave substituiu. O dispatcher exige as duas coisas: `Sync:DispatcherEnabled=true` e `owner = 'worker'`.

## Testes

`dotnet test` cobre estrutura, vetores AES-GCM contra o Node, parse da `DATABASE_URL`, ids de plataforma, JWT ES256 da Apple, o envelope SOAP da Microsoft, as regras VTEX (dia no fuso, desconto, documento, marketplace, classificação e a partição da página 31), as regras Shopify (documento, identidade, busca do dia, página, espera do balde, país e o mapeamento de um pedido), as regras Uappi (data sem fuso, filtro `dataEmissao`, subpedido, variação zero, rateio com frete de fora, URL de vitrine, bonificado e o mapeamento de um pedido), as regras Uoou (página de 50, canal da conta, crédito com frete, flag desligada, Pix que não conta como crédito, data sem fuso e o mapeamento de um pedido), as regras Nuvemshop (página de 200, cursor `Link`, idioma, `app_id` zero, frete zero, hora sem offset em UTC e o mapeamento de um pedido) as regras Tray (página de 50, data no fuso, token dentro da folga, cupom, cancelamento, desconto da linha e o mapeamento de um pedido) e as regras GA4 (dia UTC de hoje fora, filtro web/app, dedupe, tolerância e repartição sem `(other)`), as regras Google Ads (bloco de 7, campanha coberta, rollup horário, cota e orçamento) e as regras Meta (bloco de 7, espera de limite, quartil que permanece no split, `omni_purchase`, gasto que não fecha, actions horárias, ThruPlay e id apagado) e as regras TikTok (bloco de 7, `STATUS_ALL`, receita do pixel, hora ilegível, gasto que não fecha, corte de 20 mil e página incompleta) e as regras RTB House (bloco de 7, `ATTRIBUTED` em UTC, tolerância, id prefixado, hora ilegível, gasto que não fecha e advertiser que segura o dia) e as regras Apple Ads (bloco de 7, ORTZ, controle sem granularidade, tolerância, `other` com número, id cru, instalação sem toque, hora ilegível, rebase que não regrava o diário e janela de 90 e de 365) e as regras Pinterest (bloco de 7, fuso da conta, microunidades, gasto que não fecha, hora ilegível e janela de 8 dias) e as regras AppsFlyer (activity zerada, 400 que não cita KPI, soma que não fecha, id de campanha vazio, linha sem data, teto de 1 milhão, janela da Apple e TTL de 20 horas) e as regras Microsoft Ads (bloco de 7, fuso nulo no diário, `Brasilia` no horário, hora ilegível, meta zerada, gasto que não fecha e tolerância de 1%) e as regras OpenAI Ads (bloco de 7, campos de venda só no diário, rollup de anúncio para campanha, venda aplicada em `order_created`, hora ilegível, gasto que não fecha e `deleted` que vira `removed`). Os testes VTEX, Shopify, Uappi, Uoou, Nuvemshop, Tray, GA4, Google Ads, Meta, TikTok, RTB House, Apple Ads, Pinterest, AppsFlyer, Microsoft Ads e OpenAI Ads não chamam a API de produção. O cliente GA4, o do Google Ads, o do TikTok, o da RTB House, o da Apple Ads, o do Pinterest, o da AppsFlyer, o da Microsoft Ads e o do OpenAI Ads são exercitados com um handler falso. `DatabaseDecryptTests` lê o MySQL local e compara o hash com o Node; não imprime segredo. `ConnectionProbeTests` cobre a sonda da AppsFlyer: uma chamada a `/api/mng/apps` por conexão, token recusado, lista vazia, token ausente e app que não aparece.

A rodada de desempenho acrescentou testes de ordem preservada no `TaskMap.All`,
do token bucket do `RateGate` (rajada, saturação, 429, recuperação e teto
absoluto), da contagem de páginas da Tray contra o laço sequencial, dos tetos de
concorrência contra os limites documentados, da janela VTEX indivisível que volta
como parcial, da recuperação do `pageSize` da Shopify, da espera por saldo de
pontos, de um item sem `variant` que mantém produto e coleções, e dos itens além
dos 50 primeiros, mais a conferência do caminho de escrita contra o MySQL
local. A coleta GA4 acrescentou as regras do dia (filtro web/app, dedupe, tolerância e repartição de `(other)`), o cliente que pagina e refresca o token num 401, o bloco de 7 dias que permanece numa chamada quando a resposta vem completa, a repartição de transação por canal, o item sem origem na query, e a regravação do dia no MySQL local. A coleta Google Ads acrescentou blocos de 7 e de 1, campanha coberta que não duplica, rollup horário, hora inválida, quartil só no anúncio diário, categoria `funnel`, linha zerada, as quatro consultas em paralelo, o 401 que renova uma vez, a cota que não dispara o bloco seguinte, o orçamento que recusa um bloco de 4 quando restam 3, e a regravação do dia no MySQL local sem apagar a outra granularidade. A coleta Meta acrescentou a espera do header de uso e do código 80004, a página que quebra no meio, o gasto que não fecha, as actions horárias e o ThruPlay que não gravam, o split por campanha sem tirar quartil, o relatório assíncrono que só entra com `Job Completed`, a segunda conta de anúncio que segura a primeira, o dia fechado de um bloco que grava sozinho, e a regravação no MySQL local com o horário sem apagar o diário. A coleta TikTok acrescentou a espera de `40100` e a parada depois de três bloqueios, o `40002` que não repete, as páginas em paralelo com a ordem preservada, o total que muda e na segunda vez derruba, a página que quebra no meio, o gasto que não fecha, a hora ilegível, o corte de 20 mil que reparte por campanha, o bloco que cai para o dia, o horário sem funil diário, e a regravação no MySQL local com o horário sem apagar o diário. A coleta RTB House acrescentou a espera da janela de `X-Resource-Usage` e a parada no terceiro `429`, o `groupBy` recusado que não repete e parte por subcampanha, o `5xx` que para na quarta tentativa, o stats um por vez, o dia que não fecha, o advertiser aberto que segura a loja, o bloco que cai para o dia, a hora ilegível, e a regravação no MySQL local com o horário sem apagar o diário. A coleta Apple Ads acrescentou a espera de `Retry-After` e a parada quando a espera passa de dois minutos ou no terceiro `429`, o `400` que não repete, o `401` que renova o JWT uma vez, o `5xx` que para na quarta tentativa, a página sem `totalCount` que não grava, as páginas seguintes com no máximo duas em voo, o gasto que não fecha, a família aberta que segura o dia, a campanha apagada ausente que entra na consulta por id, a hora ilegível que não cai para o diário, o bloco que cai para o dia, o rebase para o fuso da loja, e a regravação no MySQL local com o horário sem apagar o diário. A coleta Pinterest acrescentou a espera de `Retry-After` e a parada no terceiro `429`, o `400` de parâmetro que não repete, o `401` que para o run, o bookmark que preserva a ordem, o gasto que não fecha, o hora a hora fora da janela de 8 dias que não grava nem apaga, o volume que cai para o relatório assíncrono, e a regravação no MySQL local com o horário sem apagar o diário. A coleta AppsFlyer acrescentou o 400 que não cita KPI e não muda o modo, o fallback quando o corpo cita `activity_sessions`, a activity zerada que não cai para o LTV, o app aberto que segura o dia, o bloco que cai para o dia, o TTL que não baixa o raw, o corte de 1 milhão que não troca a compra, a parada no terceiro `429`, o `--metrics-only` que não chama raw, a hora ilegível que fica no dia do relatório, e a regravação no MySQL local sem apagar o outro dia. A coleta Microsoft Ads acrescentou o fuso nulo no diário e o `Brasilia` no horário, a hora ilegível que não grava, a meta com zero conversões que não entra, o gasto que não fecha, o bloco que cai para o dia, o `401` que renova uma vez, a parada no segundo `401` e no developer token, a parada no terceiro `429`, o `5xx` que para na quarta tentativa, a URL com `&amp;` decodificada, o relatório vazio que apaga o dia validado, e a regravação no MySQL local com o horário sem apagar o diário. A coleta OpenAI Ads acrescentou o campo de venda que não vai no horário, o rollup de anúncio para campanha, a venda zerada de `order_created` que entra do insight, a hora ilegível que não vira zero, o gasto que não fecha, o bloco que cai para o dia, o cursor sem `last_id` que não grava, o `401` que para, a parada no terceiro `429`, o `5xx` que para na quarta tentativa, o `400` horário que não chama o diário, o `404` de conversão que ainda grava a entrega, o `400` com ids que tenta uma vez sem eles, e a regravação no MySQL local com o horário sem apagar o diário. A chave acrescentou o parse que só concede no literal `worker` e a leitura da linha no MySQL local, virando e devolvendo a chave. A fundação de integridade acrescentou o prazo por plataforma e o fuso da conta, a máquina de estados do dia, as tolerâncias, a projeção só do diário, e a evidência gravada na mesma transação do dado com rollback sem resíduo. O Meta ligado acrescentou a conferência de que métrica sem evidência não existe e de que `created_at` nunca fica nulo. São 291 no total.

A sonda ao vivo não entra no `dotnet test`, para não revogar token da Uappi a cada execução. Rodar `GET /v1/connections` de propósito.
