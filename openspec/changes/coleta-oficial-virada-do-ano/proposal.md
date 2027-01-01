# Proposta: Coleta oficial na virada do ano

## Por quê

Em 01/01/2027 o workflow `sync-official-market-data` falhou com `pending: ["cotahist/2027","cvm/2027","dividends"]`.

- **Ano novo.** A rotina cobrava o arquivo anual da B3 e o da CVM, que não existem antes do primeiro pregão (04/01) e do primeiro informe.
- **Ano anterior.** O workflow mandava o ano em UTC e a API completava com o ano em UTC. A execução de 31/12 às 21h de Brasília já pedia 2027, e o último pregão de dezembro não era coletado.
- **Proventos.** Um ticker sem resposta da BRAPI e recusado pela B3 deixa `dividends` pendente. A falha da BRAPI travava o ticker pelo resto do dia em UTC, então repetir o workflow não resolvia. Um ativo que a BRAPI não tem falhava para sempre.

## O que muda

- Sem ano informado, a API lê o ano corrente em Brasília e, em janeiro, também o anterior. O workflow deixa a escolha com a API.
- O COTAHIST do ano é cobrado a partir do dia seguinte ao primeiro pregão. Antes do pregão ele nem é baixado.
- O informe da CVM do ano é cobrado a partir de 1º de março. Antes disso é procurado, e a falta é dita sem falhar.
- O ticker sem resposta da BRAPI é pedido mais uma vez na coleta, inclusive se falhou antes no mesmo dia.
- O ticker que a BRAPI declara não ter, e nunca respondeu, conta em `notCovered`. Não é lacuna nem pendência.

## O que ainda falha o workflow

- Arquivo anual devido e ausente, ou sem um dos tickers pedidos.
- PTAX de um mês encerrado ausente.
- Ticker sem resposta da BRAPI depois da segunda tentativa e recusado pela B3.
- Ticker que a BRAPI respondia e deixou de ter, se a B3 também recusar.

## Impacto

- Contrato HTTP: nenhum. `partitions` é livre, e ganha `status`, `firstSession` e `notCovered`.
- Dados: nenhum documento muda de formato.
- Custo: em janeiro, o arquivo anual completo do ano anterior é baixado a cada execução (uma por dia útil). A segunda tentativa da BRAPI só ocorre para o que falhou e respeita a cota. A rota de cobertura não conta na cota.
- Para reverter: voltar a revisão. Nada a desfazer nos dados.
