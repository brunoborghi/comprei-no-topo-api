# Tarefas: Patrimônio diário (API)

Aceite comum da API: `dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore`, `node tools/architecture/check.cjs`, build Release `--no-incremental` e testes unitários.

## 1. Onda 1 · API

- [x] 1.1 Testes de D1.1 e `Days` em `DailyTwr`: saldo, fluxo, `estimated`, `adjusted`, dia sem pregão e o invariante com o fechamento do mês.
- [x] 1.2 Testes de D1.2 e indicadores: maior patrimônio, queda máxima pelo índice de retorno, trecho interrompido por mês bloqueado, distância do pico.
- [x] 1.3 D1.3: documento `consolidated/wealthDaily` na transação de publicação, limite de 400 KB e `wealthDailyUnavailable`.
- [x] 1.4 D1.4: rota `GET /api/v1/portfolio/wealth-daily`, com testes de período, revisão, ausência do documento e titular.
- [x] 1.5 Contrato: captura da API, `openapi.yaml` e `firestore-contract.json` no app.
- [ ] 1.6 Aceite comum da API.
- [ ] 1.7 Depois de publicado e com o pedido do titular: validação de `design.md` em `validacao.md` (era parte da 2.7).
