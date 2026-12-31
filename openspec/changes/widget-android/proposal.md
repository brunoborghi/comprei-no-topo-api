# Proposta: Widget Android (API)

O widget está na mudança de mesmo nome em `comprei-no-topo-app`. Esta parte cobre a rota que ele lê.

## Por quê

O responsável quer um widget de tela inicial no Android que mostre a variação do dia e, conforme o horário, o dado que ele procura naquele momento: maior alta e maior queda no pregão, proventos a receber depois do fechamento, resultado da semana no fim de semana.

Um widget atualiza em segundo plano, com pouca rede e pouco tempo. Hoje ele precisaria de várias leituras (`GET /api/v1/portfolio`, `/wealth-daily` e `/api/market/quotes`). E a variação do dia da carteira não existe em lugar nenhum: a cotação traz a variação de cada ativo, o app a mostra por ativo, e ninguém calcula a da carteira. É um cálculo financeiro novo, e pela E05 ele nasce na API.

## O que muda

1. **Rota de retrato:** `GET /api/v1/portfolio/widget` devolve, em uma resposta pequena, tudo o que o widget mostra.
2. **Variação do dia da carteira publicada pela API,** em percentual e em reais, com a data e a hora do dado. A variação da semana sai do mesmo jeito.
3. **Estado do pregão:** aberto, fechado ou sem pregão no dia, com o horário da próxima mudança, pelo calendário do brapi, que o cliente da API já sabe ler e ainda não usa (ver D2 em `design.md`).
4. **Cartões com validade:** a resposta traz os cartões do dia (movimentos, proventos, agenda de hoje, semana), cada um com a janela de horário em que vale e a prioridade. O widget escolhe pelo relógio do aparelho, sem nova chamada.

## O que não muda

- Nenhum cálculo de provento: "a receber" e o próximo crédito são os que `GET /api/v1/portfolio` já publica (`upcomingTotalBrl` e os lançamentos "a receber").
- Maior patrimônio e distância do topo são os de `patrimonio-diario` (`wealthPeak`, `fromPeakPct`).
- Nenhuma fonte nova de preço nem de documento: a cotação do dia vem da mesma leitura de `GET /api/market/quotes`, com o mesmo cache. Fato relevante fica para outra mudança (ver "Fora de escopo").
- Autenticação: o mesmo Bearer do Firebase e a mesma lista de acesso.

## Dependências

- `patrimonio-diario` deste repositório, publicada: a série diária e o maior patrimônio.

## Riscos

- **Cotação atrasada lida como atual.** A resposta carrega a hora do dado, e o widget a mostra. Dado de outro dia sai marcado como antigo.
- **Custo.** Um aparelho chama a rota no máximo a cada 15 minutos. A carteira e a série vêm do que está guardado. A cotação passa pelo cache de `QueryMarketQuotes`; só uma chamada com o cache vencido chega ao provedor. A tarefa 1.4 mede quantas consultas ao brapi um dia de widget soma.
- **Número novo sem referência.** Não há hoje, no app nem na API, um número igual para conferir. A tarefa 1.8 confere a variação publicada contra a série diária do dia seguinte.

## Fora de escopo

- **Fato relevante.** Investigado em 30/12/2026: o arquivo aberto da CVM (`dados.cvm.gov.br`, `IPE`) só atualiza aos domingos; a consulta em tempo real da CVM recusou acesso automatizado; a consulta de documentos de fundos da B3 responde em tempo real e filtra por CNPJ. Uma segunda mudança começa pelos FIIs.
- iOS e Web.
