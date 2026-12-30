# Tarefas: Widget Android (API)

Ler `proposal.md` e `design.md` desta pasta antes de começar. As tarefas 2.x e 3.x são do app e estão na mudança de mesmo nome em `comprei-no-topo-app`. Nenhum ticker, saldo ou valor do titular entra em arquivo versionado.

Aceite comum da API: `dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore`, `node tools/architecture/check.cjs`, build Release sem avisos e testes unitários 100% verdes, sem alterar expectativa existente.

## 1. Onda 1 · Rota de retrato

- [ ] 1.1 Leitura: regra da variação do dia em `portfolio_valuation_service.dart` (app), regra do alfinete no gráfico da Visão geral e calendário de pregão em `DailyTwr`. Responder Q-01 em `design.md`.
- [ ] 1.2 Testes e D3: variação do dia e da semana da carteira no domínio, com `partial` e o caso sem cotação.
- [ ] 1.3 Testes e D2: estado do pregão e janelas dos cartões, incluindo feriado, véspera e fim de semana.
- [ ] 1.4 Testes e D1, D2: caso de uso e rota `GET /api/v1/portfolio/widget`, com `movers`, `income` e `wealth`.
- [ ] 1.5 D4: `Cache-Control`, `ETag` e `304`.
- [ ] 1.6 Contrato: `openspec/contracts/openapi.yaml` no app, no mesmo ciclo do PR da API.
- [ ] 1.7 Aceite comum da API.
- [ ] 1.8 Depois de publicado e com o pedido do titular: conferir a resposta contra a Visão geral do app no mesmo minuto.
