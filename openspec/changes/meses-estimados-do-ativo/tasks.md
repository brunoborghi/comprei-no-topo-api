# Tarefas

- [x] 1.1 Testes de aceitação: taxa, motivo, mês confirmado, mês bloqueado, mês a custo, série confirmada e risco sem alteração, gravação e leitura do documento anterior.
- [x] 1.2 Código e contrato (`contracts.runtime.json` e `runtime.sha256`).
- [x] 1.3 Testes e código do risco do ativo com meses estimados, e contrato.
- [x] 1.3.1 Risco do ativo cujos meses são todos estimados pela própria série confirmada, com CDI e Ibovespa ausentes.
- [ ] 1.4 App, mudança de mesmo nome: copiar o contrato, atualizar `openapi.yaml`, ler `estimatedMonths` e mostrar `estimate` e `estimatedN` no risco do ativo.
- [ ] 1.5 Conferir em produção, depois do deploy e da consolidação: em `GET /api/v1/portfolio`, os meses vazios do ativo têm `gap = income_coverage` e aparecem em `estimatedMonths`; em `risk.rows`, o ativo com menos de 12 meses confirmados tem `estimate = estimated_months` e `estimatedN`.
