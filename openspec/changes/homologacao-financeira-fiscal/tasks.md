# Tarefas

Cada item cita a tarefa de origem. Os caminhos são relativos a `openspec/changes/archive/` em `comprei-no-topo-app`. Registrar só contagens e diferenças: saldos, tickers e extratos do titular ficam fora do repositório.

## 1. Carteira real depois do deploy

- [ ] 1.1 Conferir renda fixa, previdência, Tesouro e ativos em dólar após a reconciliação (bff 6.2, official 4.2, profitability 5.2). A validação de 28/12 (`2026-12-29-paridade-rentabilidade/validacao.md`) cobre parte: começar pelo que ela não cobre.
- [ ] 1.2 Conferir cripto, desdobramentos e a tabela mensal da carteira (retornos 4.2 a 4.6, rentabilidade 5.2 a 5.4).
- [ ] 1.3 Conferir os dois bancos por titular e a recusa do acesso direto no ambiente de destino (e05).
- [ ] 1.4 Investigar as exceções sem causa provada da validação de 28/12: classes Ações BR e Stocks EUA e os ativos fora da tolerância.

## 2. Aceite financeiro da etapa 2

- [ ] 2.1 Comprovar proventos, conversões e baixas com documentação independente (14 a 14e; 24, seções 4.2 e 5).
- [ ] 2.2 Conferir resposta da API e backup da mesma massa, com duas contas (23, 2.2; 24, 3.2, 3.3 e 4.1). A tela e o CSV ficam em `homologacao-carteira-real`, no app.
- [ ] 2.3 Medir custo mensal e tempo de resposta com telemetria autorizada (23, 3.4; 24, 6.2).
- [ ] 2.4 Ensaiar a reversão por domínio (23, 3.5; 24, 6.3).

## 3. Fiscal

- [ ] 3.1 Matriz fiscal por exercício, com fonte oficial e revisor (08, 2.1 e 2.2; 15, 2.3).
- [ ] 3.2 Conferir resgates parciais, dois CDBs do mesmo emissor, DARF de renda fixa e Bens e Direitos (08, 1.2; 24, 5.3).
