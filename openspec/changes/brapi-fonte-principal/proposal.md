# Proposta: BRAPI como fonte principal da B3 (API)

## Por quê

O titular contratou a BRAPI Pro em 30/12/2026: 500.000 requisições por mês, 20 ativos por requisição, mais de 10 anos de histórico com preço bruto e ajustado, proventos com o valor pago na época e a data de pagamento. A chave é a mesma que já está em `BRAPI_TOKEN`.

O código ainda trata a BRAPI como plano gratuito: 30 requisições por dia, um ticker por vez, cotação uma vez por dia. Por isso a cotação e as velas da B3 dependem do Yahoo, que não é contratado, não publica data de pagamento, entrega fechamento só ajustado e falha em silêncio. Proventos dependem de endpoints públicos da B3 que travam, e o IFIX mensal vem de raspagem.

O estudo completo está em `estudo.md`; a referência dos endpoints, em `referencia-brapi.md`.

## O que muda

- A BRAPI passa a ser a primeira fonte de cotação, velas, fechamentos, proventos, eventos de quantidade, catálogo e perfil de ativos da B3. Yahoo, B3, CVM e maisretorno viram reserva e conferência.
- O racionamento do plano gratuito sai. Entram um teto diário de 12.000 requisições, lotes de 20 tickers, limite de 8 chamadas simultâneas e corte por cota restante do mês.
- A API passa a usar os endpoints `v2` da BRAPI por um cliente tipado. As chamadas antigas (`/api/quote/{ticker}`, `/api/quote/list`) saem na Onda 3.
- Proventos usam `rawRate`, o valor pago na época, em vez de desfazer o ajuste por bonificação. Desdobramento, grupamento e bonificação passam a ser emitidos como eventos a partir de `stockDividends`.
- O fechamento diário de ações passa a ser guardado, bruto e ajustado.
- A reserva de Tesouro deixa de ser a tabela fixa no código.
- Uma chave de ambiente (`MARKET_B3_PRIMARY`) devolve a ordem antiga sem deploy de código.

## O que não muda

- Rotas, campos e códigos de `/api/market/*` e `/api/v1/portfolio/*` nas Ondas 0 e 1. O enum `source` já tem `brapi`.
- Janela de proventos já conciliada: nenhuma fonte a regrava sozinha.
- Identificador do evento de provento (`{ticker}_{tipo}_{dataEx}_{valor}`).
- Fontes de EUA, cripto, índices de fora, dólar ao vivo, PTAX, Selic, CDI, IPCA, Focus e fluxo de investidores.
- A chave continua só no backend, enviada só no cabeçalho `Authorization`.
- O contador de uso em `market/shared/usage/brapi`, a pausa no `429` e a falha por fonte de `pendencias-da-carteira` D1.3. Mudam os números, não o mecanismo.

## Dependências

- `pendencias-da-carteira`: a tarefa 1.4a (ler a resposta da BRAPI para a ação com bonificação) é feita na sondagem da Onda 0 desta mudança. A Onda 1B desta mudança só começa depois da Onda 2 daquela publicada.
- App: mudança de mesmo nome em `comprei-no-topo-app`. As tarefas do app dependem da Onda 1 da API publicada.
- `brapi-fundamentos` e `brapi-acompanhamento` dependem da Onda 0 desta.

## Riscos

- **Cota.** Não está provado se um lote de 20 tickers conta como 1 requisição. A sondagem responde antes de qualquer troca de fonte; se contar 20, os tetos de `design.md` D0.3 são revistos antes da Onda 1.
- **Rentabilidade homologada.** Trocar a fonte do fechamento pode mexer em retorno já conferido. A Onda 2 compara BRAPI e COTAHIST mês a mês e só troca a ordem com divergência menor que 0,5% em todos os ativos em carteira; o resto fica no COTAHIST e vira relatório.
- **Testes do plano gratuito.** `BrapiCeilingTests`, `BrapiDailyAnswerTests` e `BrapiQuotaTests` afirmam os padrões 30, 5 e 10 e "Yahoo primeiro". Esta mudança autoriza reescrever essas expectativas, e só essas, listadas em `tasks.md`.
- **Repositório público.** Nenhum ticker, saldo ou valor do titular em código, teste, log, commit ou PR. As respostas gravadas da sondagem usam só os tickers de teste da BRAPI.
