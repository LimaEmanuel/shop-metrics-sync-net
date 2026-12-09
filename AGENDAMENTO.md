# Agendamento do Mkt.Sync

Plano para a fila, o planner e o dispatcher. Não começa enquanto os diffs de um dia real da GA4, do Google Ads, do Meta, do TikTok, da RTB House, da Apple Ads, do Pinterest, da AppsFlyer, do Microsoft Ads e do OpenAI Ads não tiverem rodado. Até lá o Next continua dono da fila em produção, `Sync:DispatcherEnabled` fica `false` e nenhum cron ou rota de `src/lib/sync/` muda.

O contrato a copiar é o que já roda em produção:

- `src/lib/sync/sync-queue.ts` — enfileirar, claim, lease, reap, settle
- `src/lib/sync/job-queue.ts` — prioridade, lease de 2 minutos, renovação a cada 20 segundos
- `src/lib/sync/sync-planner.ts` — o que entra na fila e com qual prioridade
- `src/lib/sync/sync-runner.ts` — um processo só segura o lock `dispatcher`
- `src/lib/sync/runtime-lock.ts` — linha em `sync_runtime_locks`

As tabelas continuam `sync_jobs`, `sync_ledger` e `sync_runtime_locks`. O coletor de cada plataforma não é reescrito: o dispatcher chama a mesma coleta que o CLI já usa.

## O que fica de fora

Merchant Center, catálogo de criativos e snapshot de estoque continuam nos crons do Next. Este plano só cobre o sync das 16 plataformas.

Dois processos não podem coletar a produção ao mesmo tempo. A cota da Meta, do Google Ads, da AppsFlyer e das lojas é a mesma que o Next usa. Por isso não há modo sombra contra o banco de produção. O MySQL do worker continua recusando host que não seja loopback até o flip.

## Política, igual à do Next

Prioridade, menor primeiro: manual 0, lote 5, hoje 10, ontem 15, recente 20, retry de dia 25, auditoria 28, reconciliação 30, backfill 40.

Hora a hora de loja, Google, Meta e TikTok ocupa a folga da faixa anterior (`hourlyQueuePriority`). GA4 e AppsFlyer não têm horário.

Releitura diária, pela idade do dia no fuso da conta:

| Idade | Intervalo | Prioridade |
|---|---|---|
| 0 (hoje) | regra própria, abaixo | hoje |
| 1 | 3 h | ontem |
| 2 a 7 | 12 h | recente |
| 8 a 35 em anúncio e GA4, 8 a 30 em loja | 24 h | reconciliação |

Hoje, hora a hora, só depois do minuto 2. O daily de anúncio de hoje repete quando a última leitura é anterior ao começo da hora. Na loja, o job da hora já grava o dia. Ontem hora a hora, só em anúncio, no máximo a cada 5 horas. GA4 não pede o dia de hoje em UTC.

Dias consecutivos da mesma prioridade viram um job de no máximo 7 dias. Uma rodada enfileira no máximo 600 jobs. Job ativo que já cobre o intervalo não é duplicado; se o existente está `pending` e o novo é mais urgente, a prioridade desce.

Backfill, no máximo a cada 5 minutos: 2 jobs ativos por conta e plataforma, do dia seguinte à janela de releitura até o piso da plataforma, do mais novo para o mais antigo. Loja sem buraco fecha o lifetime. Erro no ledger espera `next_retry_at`.

Chave de cota: loja é `plataforma:conta`, porque a classificação de cliente lê os pedidos anteriores da mesma conta. Anúncio usa o id externo (`metaAdAccountId`, `googleAdsCustomerId`, e o equivalente das outras redes). AppsFlyer usa `appsflyerConnectionId`. A chave cabe em 191 caracteres.

Claim: um `FOR UPDATE` na linha `claim` de `sync_runtime_locks`, teto de running por plataforma e por chave de cota, pausa e orçamento de operações. Lease de 2 minutos. Quem não renova volta para `pending`. Lock do dispatcher: 60 segundos, renovado a cada 15 segundos. Lock do planner: 5 minutos. Um processo só despacha.

## Fases

Cada fase termina com teste e com o dispatcher desligado. Nenhuma chama API de anúncio ou de loja.

### 1. Lock e fila

Arquivos novos: `src/Mkt.Sync.Persistence/Scheduling/RuntimeLockStore.cs` e `SyncJobStore.cs`. Regras de prioridade, lease e retry em `src/Mkt.Sync.Core/Scheduling/`.

O store faz o que `tryAcquireRuntimeLock`, `enqueueSyncJobs`, `claimSyncJobs`, `reapExpiredLeases` e `settleFinishedJob` fazem, contra o MySQL local. O teste cria uma conta descartável, enfileira dois intervalos sobrepostos, vê o segundo ser deduplicado, faz o claim respeitar o teto e devolve o job quando o lease vence.

### 2. Planner puro

Arquivo: `src/Mkt.Sync.Core/Scheduling/PlannerPolicy.cs`. Entrada: agora, fuso, plataformas da conta, linhas de ledger e jobs ativos. Saída: a lista de enfileiramentos, já ordenada e cortada em 600.

O teste fixa o relógio e confere, sem banco: GA4 e AppsFlyer sem horário, bloco de 7 dias, hoje de anúncio uma vez por hora, loja sem daily separado de hoje, backfill parado quando já há 2 jobs, e erro com `next_retry_at` no futuro fora da fila.

### 3. Planner gravando

`PlannerStore` lê contas syncáveis, ledger e jobs ativos no MySQL local e grava o que a política devolveu. `POST` interno não existe ainda. Um teste de integração roda duas vezes e a segunda não cria job novo.

### 4. Dispatcher

`DispatcherWorker` deixa de só registrar "ainda sem implementação". Com `Sync:DispatcherEnabled=true` ele pega o lock `dispatcher`, faz reap, claim e chama o coletor da plataforma. O CLI continua o caminho manual; os dois passam por um método `RunAsync(accountId, from, to, granularity, cancellationToken)` em cada plataforma, extraído do CLI sem mudar a regra de fechamento do dia.

Ctrl-C e cancelamento de job devolvem o que não terminou. Falha permanente não volta para a fila; falha transitória respeita o mesmo atraso do Next. O teste usa um coletor falso. Nenhum teste desta fase abre `graph.facebook.com` nem as outras APIs.

`POST /v1/syncs` enfileira um intervalo manual com prioridade 0, no mesmo formato de conta, plataforma, `from`, `to` e granularidade. Não dispara coleta se o dispatcher estiver desligado: o job fica `pending`.

### 5. Flip único

Só depois dos diffs de um dia real e com as fases 1 a 4 verdes no MySQL local.

**Substituído em 8 dez 2026 pela chave de posse.** O que antes eram quatro passos
em lugares diferentes virou uma linha de banco que os dois motores leem,
`sync_control.owner` (`next` | `worker`): virar é um UPDATE, voltar é o mesmo
UPDATE ao contrário, sem deploy em nenhum dos sentidos. Ver `STATUS.md`, "A chave
de posse". Os quatro passos abaixo ficam como registro do que a chave resolve:

Numa janela só:

1. O worker passa a usar o MySQL de produção por uma configuração explícita. A recusa de host que não seja loopback continua valendo para sonda, CLI e teste. O processo agendado é o único que recebe o host de produção.
2. `Sync:DispatcherEnabled=true` nesse processo. Ele segura o lock `dispatcher`.
3. A Vercel fica com `SYNC_RUNNER=worker`. O pump em `src/app/api/cron/sync-pump/route.ts` já sai sem despachar quando o lock `dispatcher` está válido. Se o lock expira, o pump assume de novo. O worker precisa permanecer de pé; senão a coleta volta para o Next e os dois não podem se sobrepor.
4. O cron do planner no Next deixa de enfileirar e passa a só acordar o worker. A fila nova nasce no .NET.

Voltar atrás é desligar o worker e tirar `SYNC_RUNNER=worker`, para o pump voltar a ser o dono mesmo com o lock livre.

## Ordem de revisão

Fase 1 antes da 2. A 2 não depende de banco e pode ser escrita em paralelo com a 1, mas a 3 só cola as duas. A 4 depende da 1. A 5 depende dos diffs e das quatro fases.
