# Tarefas: Widget Android (API)

Ler `proposal.md` e `design.md` desta pasta antes de começar. As tarefas 2.x e 3.x são do app e estão na mudança de mesmo nome em `comprei-no-topo-app`. Nenhum ticker, saldo ou valor do titular entra em arquivo versionado.

Aceite comum da API: `dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore`, `node tools/architecture/check.cjs`, build Release sem avisos e testes unitários 100% verdes, sem alterar expectativa existente.

## 1. Onda 1 · Rota de retrato

- [x] 1.1 Calendário de pregão: `BrapiClient.CalendarAsync` com guarda anual e `IsBusinessDay` de reserva. Testes com 24 e 31 de dezembro, Carnaval, Quarta de Cinzas (sessão parcial) e feriado comum.
- [x] 1.2 Testes e D3: variação do dia e da semana da carteira no domínio, com aporte no dia, renda fixa, ativo em dólar, `partial` e o caso sem cotação. Responder Q-02 em `design.md`.
- [x] 1.3 Testes e D2: estado do pregão e janelas dos cartões, incluindo feriado, véspera e fim de semana.
- [x] 1.4 Testes e D1, D2: caso de uso e rota `GET /api/v1/portfolio/widget`, com `movers`, `income` e `wealth`. Consultas ao brapi: conta em D5, medida real em 1.8.
- [x] 1.5 D4: `Cache-Control`, `ETag` e `304`.
- [ ] 1.6 Contrato.
  - [x] Captura da API com a rota nova, só com acréscimos.
  - [ ] `openapi.yaml` e captura no app. A captura do app está atrás da `main` da API por causa de `brapi-acompanhamento` (tarefa 0.1 dela); a rota entra depois dessa revisão.
- [ ] 1.7 Aceite comum da API. Local verde em 31/12/2026; falta o CI, com os emuladores.
- [ ] 1.8 Depois de publicado e com o pedido do titular: conferir saldo e proventos contra a Visão geral no mesmo minuto, e a variação do dia contra a série diária no dia seguinte.
