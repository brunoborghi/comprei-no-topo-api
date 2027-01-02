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

- [ ] 1.1 Listar os pontos de entrada das rotinas (`AlertsWorker`, `FundamentalsWorker`, `MarketRoutines`, `PortfolioFundamentalsWorker`, `PortfolioMaintenanceWorker`, `WealthHistoryBackfill`) e as chaves de reserva que cada um usa. Montar a tabela ponto de entrada → `job` e comparar com a lista de D3. Diferença se resolve no catálogo do app, num PR lá, antes de seguir.
- [ ] 1.2 Copiar `tool/analytics/server-events.json` do app para `tests/CompreiNoTopo.Tests/server-events.json`. `ProductEvent` e as fábricas de `ProductEvents` (D1). Teste que compara nomes, parâmetros e listas fechadas com a cópia (D3).
- [ ] 1.3 Conferir na documentação atual do Measurement Protocol do GA4 o endpoint, o corpo e os limites. `GaMeasurementSender` e `NoProductEvents` (D2). Testes com um manipulador HTTP falso: corpo de evento de conta e de rotina; sem tempo de engajamento e sem sessão; teto de 2 segundos; erro e tempo esgotado não lançam; o segredo não aparece em nenhum registro; sem configuração, o registrado é `NoProductEvents` e nenhuma chamada sai.
- [ ] 1.4 `AnalyticsConsent` (D5). Testes: ausente envia, desligado não envia, falha na leitura não envia, guarda de 10 minutos.
- [ ] 1.5 `server_job_completed` e `server_job_failed` no ponto de entrada de cada rotina (D4). Testes: uma execução gera um evento, ainda que reserve várias chaves; reserva perdida em todas as partes e ensaio não geram; parte incompleta gera `partial`; rotina por carteira não leva a conta; exceção gera `server_job_failed` com o tipo e sem a mensagem; a rotina devolve o mesmo resultado com o envio falhando.
- [ ] 1.6 `notice_sent` em `AlertsWorker.FireAsync` (D4). Testes: os três valores de `result`; um evento por aviso gravado; ensaio não envia; conta com a medição desligada não envia; título e corpo não aparecem no evento.
- [ ] 1.7 Aceite comum da API.

## 2. Onda 2 · Publicação

- [ ] 2.1 Com o titular: gravar a chave do fluxo "Servidor" no Secret Manager e ligar `GA_API_SECRET` e `GA_MEASUREMENT_ID` ao serviço em `deploy-cloudrun.yml`. Conferir que o valor não aparece em registro de deploy.
- [ ] 2.2 Depois do deploy: validar um corpo de cada evento no endpoint de depuração do Measurement Protocol; rodar a avaliação de alertas e uma rotina de coleta e conferir os eventos no tempo real do GA4; conferir no dia seguinte que `srv.jobs` não aparece como usuário ativo.
- [ ] 2.3 `jornada-de-ia` desta pasta: acrescentar, em cada onda aberta que gera conteúdo para a conta (carta da semana, balanço em linguagem simples), a tarefa dos eventos `ai_content_generated` e `ai_content_failed`, que entram primeiro no catálogo do app.
- [ ] 2.4 `openspec/project.md`: uma linha dizendo que mudança que cria rotina ou gera conteúdo para a conta declara o evento de servidor, definido no catálogo do app.
