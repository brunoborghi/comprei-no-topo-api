# Tarefas

- [x] 1.1 Testes de aceitação: vacância física em todo fundo, validade da financeira, relatório gravado antes da mudança, DY completado, DY existente preservado, indicador desligado, outro CNPJ, mesma resposta no perfil e motivos da falta da BRAPI.
- [x] 1.2 Código e README.
- [x] 1.3 Contrato (`contracts.runtime.json` e `runtime.sha256`).
- [x] 1.3.1 DY vencido dá lugar ao da leitura do fundo, e FII que só a leitura tem deixa de ser 404.
- [ ] 1.4 App, mudança de mesmo nome: copiar o contrato, atualizar `openapi.yaml`, ler `financialVacancy` e `dividendYieldOrigin` e retirar a dedução do tipo de vacância pela origem.
- [ ] 1.5 Conferir em produção, depois do deploy: em `GET /api/v1/market/fundamentals/BTLG11`, `vacancyPct` igual à de `/fii/BTLG11`, `financialVacancy` presente, DY preenchido e o motivo em `unavailable`.
- [ ] 1.6 Renovar a vacância financeira do BTLG11 a cada relatório do gestor.
