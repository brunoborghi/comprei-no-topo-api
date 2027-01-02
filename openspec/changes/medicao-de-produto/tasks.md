# Tarefas: Medição de produto (API)

Ler `proposal.md` e `design.md` desta pasta antes de começar, e `catalogo.md` (seção 4.10) e `decisoes.md` na mudança de mesmo nome em `comprei-no-topo-app`. Nenhum identificador de conta, ticker do titular, identificador do fluxo ou segredo entra em arquivo versionado.

Aceite comum da API: `dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore`, `node tools/architecture/check.cjs`, build Release sem avisos e testes unitários 100% verdes, sem alterar expectativa existente.

**Depende do app:** onda 1 de `medicao-de-produto` na `main` de `comprei-no-topo-app` (catálogo e `tool/analytics/server-events.json`). A tarefa 2.1 depende da onda 0 de lá (fluxo "Servidor" e chave, feitos pelo titular).

## 0. Regras do perfil (não depende do app)

- [x] 0.1 Com o pedido do titular, depois do PR integrado e **antes** do deploy do app que grava `analyticsEnabled` e `analyticsNoticeSeen`: publicar `tools/firestore/named.rules` no banco nomeado, pelo procedimento de `docs/arquitetura/seguranca.md`, e conferir que a release ativa é a publicada e que o titular grava os dois campos. Registrar data, hora e o resultado aqui. Sem isso, o banco recusa a gravação do app.
  - Publicadas pelo titular em 02/01/2027, a partir do commit `9dd12fde` da main (depois do merge do PR 168), com o modo rua da Onda 1 junto. Confirmação recebida às 06:14, horário de Brasília; a hora exata da publicação não foi informada.
  - A publicação saiu depois do deploy da Web do app (`d6c50d1d`, mesmo dia), e não antes: nesse intervalo, a chave de medição não salvava e o aviso não ficava marcado como visto.
  - Não informado: a conferência da release ativa e a gravação dos dois campos pelo titular. Fica com a tarefa 1.11 do app, no endereço publicado.
  - Próxima publicação das regras (modo rua, Onda 3, PR 179): só de um commit que contenha `7623132`. Publicar regras sem os dois campos bloqueia a gravação do perfil de quem já os tem.

## 1. Onda 1 · Envio e eventos

- [x] 1.1 Listar os pontos de entrada das rotinas (`AlertsWorker`, `FundamentalsWorker`, `MarketRoutines`, `PortfolioFundamentalsWorker`, `PortfolioMaintenanceWorker`, `WealthHistoryBackfill`) e as chaves de reserva que cada um usa. Montar a tabela ponto de entrada → `job` e comparar com a lista de D3. Diferença se resolve no catálogo do app, num PR lá, antes de seguir.
  - Conferido no código em 02/01/2027. A lista de `job` de D3 cobre tudo; nada mudou no catálogo do app.

    | Ponto de entrada | `job` | Chaves de reserva |
    |---|---|---|
    | `AlertsWorker.EvaluateAsync` (rota `alerts/evaluate`) | `alerts_evaluate` | `alerts` |
    | `MarketRoutines.Official` (rota `sync-official`) | `sync_official` | `official` |
    | `MarketRoutines.Flow` (rota `sync-investor-flow`) | `sync_investor_flow` | `investor-flow` |
    | `MarketRoutines.Fundamentals` (rota `sync-fundamentals`), na chamada a `FundamentalsWorker.Collect` | `sync_fundamentals` | `table/brapi-stocks`, `table/brapi-fiis`, `table/resultado`, `table/fii_resultado`, `fundamentals/compare/<resumo>` |
    | `PortfolioFundamentalsWorker.Sweep` | `portfolio_fundamentals` | `fundamentals/<classe>/<ativo>/<conta ou vazio>`, `fundamentals/brapi/<resumo>`, `fundamentals/compare/<resumo>` |
    | `PortfolioMaintenanceWorker.Sweep` | `portfolio_maintenance` | `maintenance` |
    | `WealthHistoryBackfill.Recover`, uma rodada por `PortfolioFundamentalsWorker.Sweep` | `wealth_backfill` | `history/<conta>` |

  - Divergência de D4: só quatro rotinas têm rota. Manutenção, carteiras e histórico rodam dentro de `sync-fundamentals`. Cada família envia o próprio evento, então uma chamada dessa rota gera até quatro, e `sync_fundamentals` mede só as tabelas de mercado.
- [x] 1.2 Copiar `tool/analytics/server-events.json` do app para `tests/CompreiNoTopo.Tests/server-events.json`. `ProductEvent` e as fábricas de `ProductEvents` (D1). Teste que compara nomes, parâmetros e listas fechadas com a cópia (D3).
  - Cópia do `server-events.json` da `main` do app em `eeb2ccb7`. O teste descobre as fábricas por reflexão: uma nova entra na conferência sozinha.
  - Ticker fora do formato que o app aceita não gera `notice_sent`, porque o campo do alerta é texto de quem o criou.
- [x] 1.3 Conferir na documentação atual do Measurement Protocol do GA4 o endpoint, o corpo e os limites. `GaMeasurementSender` e `NoProductEvents` (D2). Testes com um manipulador HTTP falso: corpo de evento de conta e de rotina; sem tempo de engajamento e sem sessão; teto de 2 segundos; erro e tempo esgotado não lançam; o segredo não aparece em nenhum registro; sem configuração, o registrado é `NoProductEvents` e nenhuma chamada sai.
  - Conferido em 02/01/2027 na referência, no guia de envio e no de validação do Measurement Protocol (abas gtag.js): `POST https://www.google-analytics.com/mp/collect`, `measurement_id` e `api_secret` na query, corpo com `client_id`, `user_id` e `events[].name/params`; até 25 eventos por chamada, 25 parâmetros por evento, 100 caracteres por valor e 130 kB por corpo; 204 mesmo para corpo inválido; não repetir a mesma requisição.
  - Divergência de D2: a documentação aceita em `client_id` dois números positivos unidos por ponto, ou o cookie do site. `srv.<hash>` e `srv.jobs` não estão nesses formatos. O de conta passou a ser dois números tirados do SHA-256 da conta; o de rotina, `1.1`. Na tarefa 2.2, procurar `1.1` no lugar de `srv.jobs`.
  - A documentação diz que, sem `session_id` e `engagement_time_msec`, o evento pode não contar direito nas métricas de sessão e de usuário, inclusive no Tempo real. Seguimos sem os dois, como decidido. Na tarefa 2.2, a falta no Tempo real não prova falha: conferir também no relatório do dia seguinte.
  - A política de resiliência comum registra a mensagem da exceção, que poderia trazer a URL. O último manipulador do cliente troca a exceção por uma só com o tipo, e o teste cobre esse caminho.
- [x] 1.4 `AnalyticsConsent` (D5). Testes: ausente envia, desligado não envia, falha na leitura não envia, guarda de 10 minutos.
  - Lê só o campo `analyticsEnabled`, uma vez por conta a cada 10 minutos, mesmo com vários avisos juntos. Quem desliga a medição pode ter evento enviado por até 10 minutos.
- [x] 1.5 `server_job_completed` e `server_job_failed` no ponto de entrada de cada rotina (D4). Testes: uma execução gera um evento, ainda que reserve várias chaves; reserva perdida em todas as partes e ensaio não geram; parte incompleta gera `partial`; rotina por carteira não leva a conta; exceção gera `server_job_failed` com o tipo e sem a mensagem; a rotina devolve o mesmo resultado com o envio falhando.
  - Regras que o plano não dizia e o código precisou:
    - Recibo de execução já concluída conta como nada executado: sozinho não gera evento, e ao lado de outra parte não torna o resultado `partial`.
    - Coleta que responde 503 com pendências, sem exceção, sai como `partial`. Vale também para o fluxo de investidores, que tem uma parte só.
    - Descoberta de ativos que falha antes da reserva em `sync-official` sai como `server_job_failed`. Publicação pausada, pedido inválido e falta de ativos ou de banco não enviam.
    - Avaliação de alertas com aviso não gravado ou envio recusado sai como `partial`.
  - O evento sai depois de liberada a reserva. `sync-fundamentals` pode levar até 6 segundos a mais (três envios em sequência) se o GA não responder.
- [x] 1.6 `notice_sent` em `AlertsWorker.FireAsync` (D4). Testes: os três valores de `result`; um evento por aviso gravado; ensaio não envia; conta com a medição desligada não envia; título e corpo não aparecem no evento.
  - Os avisos são enviados juntos depois da avaliação, com até 2 segundos no total, para o GA lento não consumir a reserva de 240 segundos. O que não couber nesse tempo se perde.
  - `refused` cobre também envio interrompido e leitura de aparelhos que falhou, porque o catálogo não tem outro valor. O aviso de limite de alertas (`alerts_limit`) não passa por `FireAsync` e não tem tipo no catálogo: não gera evento.
- [x] 1.7 Aceite comum da API.
  - Em 02/01/2027, na máquina local: build Release sem avisos, formatação, arquitetura e 2.314 testes unitários verdes, sem expectativa alterada. Integrações rodadas com o emulador: `Fundamentals` (51) e `Operations` (48). `Layout`, `Rules`, `Identity`, `Recovery`, `Fiscal`, `Workload` e `Authority` ficaram para o CI do PR.
  - Nenhum evento chegou ao Google: o envio real só se confere na onda 2, depois da configuração.

## 2. Onda 2 · Publicação

- [ ] 2.1 Com o titular: gravar a chave do fluxo "Servidor" no Secret Manager e ligar `GA_API_SECRET` e `GA_MEASUREMENT_ID` ao serviço em `deploy-cloudrun.yml`. Conferir que o valor não aparece em registro de deploy.
  - Código pronto: o deploy passa `GA_MEASUREMENT_ID` da variável do repositório e só referencia `GA_API_SECRET` quando ela tem valor. Sem a variável, nada muda no serviço. O executor de rotinas (`render_worker.py`) copia os dois da revisão da API, quando existem.
  - Falta, do titular, nesta ordem: conceder `roles/secretmanager.secretAccessor` em `GA_API_SECRET` à conta da API e à do executor de rotinas; criar a variável `GA_MEASUREMENT_ID` no repositório; rodar o deploy; refazer o executor de rotinas pelo procedimento de `docs/arquitetura/rotinas.md`, porque `alerts_evaluate` e as coletas rodam nele. Depois, conferir a referência na revisão servida e o registro do deploy.
- [ ] 2.2 Depois do deploy (as rotinas usam o `client_id` `1.1`, e não `srv.jobs`: ver a nota da 1.3): validar um corpo de cada evento no endpoint de depuração do Measurement Protocol; rodar a avaliação de alertas e uma rotina de coleta e conferir os eventos no tempo real do GA4; conferir no dia seguinte que `srv.jobs` não aparece como usuário ativo.
- [x] 2.3 `jornada-de-ia` desta pasta: acrescentar, em cada onda aberta que gera conteúdo para a conta (carta da semana, balanço em linguagem simples), a tarefa dos eventos `ai_content_generated` e `ai_content_failed`, que entram primeiro no catálogo do app.
- [x] 2.4 `openspec/project.md`: uma linha dizendo que mudança que cria rotina ou gera conteúdo para a conta declara o evento de servidor, definido no catálogo do app.
