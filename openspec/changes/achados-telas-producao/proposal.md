# Proposta: Achados nas telas de produção (API)

## Por quê

A conferência das telas de produção em 31/12/2026 encontrou três defeitos de leitura na API:

- O relatório de risco mantinha os 20 primeiros ativos em ordem alfabética, inclusive encerrados. Um ativo com posição ficava sem volatilidade, beta e Sharpe por causa do nome.
- No gráfico intradiário, a fonte acrescenta o último preço ao fim da série. Depois do pregão, ele aparecia como uma vela a mais, sem volume e com os quatro preços iguais.
- O título do calendário trocava "Dividendo" por "Dividendoo" e repassava "RENDIMENTO" como a fonte escreve.

## O que muda

- **Risco.** Toda posição aberta tem linha. A matriz de correlação continua em 20 ativos, escolhidos pelo maior saldo. Posição encerrada só ocupa vaga que sobra. `omittedInstruments` passa a contar as posições abertas fora da matriz.
- **Velas.** O preço acrescentado depois do pregão fecha a vela anterior.
- **Calendário.** O título usa "Dividendo", "Rendimento" e "Amortização", qualquer que seja a grafia da fonte.

## O que não muda

- A amostra mínima de 12 meses confirmados e o motivo `insufficient_overlap`. O uso de meses estimados está em `meses-estimados-do-ativo`.
- Velas diárias, semanais e mensais, pregão aberto e cripto.
- `label` do evento guardado, que outras leituras comparam.

## Impacto

- Especificações: `portfolio-api-and-persistence` e `dados-de-mercado-public-and-dumps`.
- Contrato HTTP: sem rota, campo ou status novo.
- Dados: nenhuma gravação nova. Reverter o código basta.
- App: sem alteração obrigatória.
