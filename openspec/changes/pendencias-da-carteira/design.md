# Design: Pendências da carteira (API)

A decisão D2.5 e o prazo de um dia útil da tela estão na mudança de mesmo nome em `comprei-no-topo-app`.

Caminhos da API relativos a `comprei-no-topo-api/src/`. Abreviações: `Dom` = `CompreiNoTopo.Domain/Services/`, `App` = `CompreiNoTopo.Application/UseCases/Portfolio/`, `Mkt` = `CompreiNoTopo.Infrastructure/Market/`.

Os pontos do código citados vêm de `main` em 28/12/2026. Confirme antes de editar.

## Regras gerais

- Teste de aceite antes do código, no molde dos testes vizinhos.
- Nenhum ticker, saldo ou valor do titular em código, teste, log, commit ou PR. Os testes usam livros sintéticos. O diagnóstico descreve o ativo pelo tipo ("uma ação com bonificação em 2025").
- Diferenciar zero, ausente e estimado. Todo número que dependa de aproximação leva um código de estimativa; um número com fonte documental não leva.
- Não alterar expectativa de teste existente para fazer passar. Se um teste de replay mudar, parar e reportar.
- Não lançar no livro o valor do arquivo importado. Ele só confirma data.
- Cada onda é um PR na API. A Onda 2 tem também um PR no app, depois do da API.

## Onda 1 · Proventos e preços que faltam

### D1.0 Diagnóstico (somente leitura)

O resultado entra em `diagnostico.md` nesta pasta.

1. **Parcela gêmea (P1).** Montar um livro sintético com dois eventos do brapi de mesma data ex, mesmo valor e datas de pagamento diferentes. Seguir do `ParseBrapiCashDividends` (`Mkt/MarketProxyService.Dividends.cs`) até `incomeBook.rights` e anotar onde um dos dois some. Candidatos: `CanonicalizeServerEvents`, `MergeCollectedHistory`, a gravação por `Id` no repositório e `CorporateDividendCanonicalizer`.
2. **Bonificação (P2).** Para uma ação com bonificação recente, ler a resposta bruta do brapi (`dividendsData.stockDividends`): presença do evento, texto de `label`, `factor` e `lastDatePrior`. `BrapiQuantityFactors` só aceita `BONIFICACAO`, `DESDOBRAMENTO` e `GRUPAMENTO` em maiúsculas e sem acento. Verificar também se o evento persistido foi gravado antes de a bonificação existir e nunca foi reposto.
3. **Brapi ausente (P3).** Para duas das ações que só têm eventos do Yahoo, chamar o brapi com o token do servidor, fora do prazo de 3 s. Registrar: há `cashDividends`? Em quanto tempo responde? A chave de pausa (`brapi:paused:*`) estava ligada?
4. **Preço diário (P5).** Confirmar em `App/TwrMarketRefresh.cs` quais classes entram na extensão e, em `Mkt/TreasuryPriceService.cs`, que as linhas diárias do CSV são descartadas.

Critério de saída: cada "a confirmar" de `proposal.md` vira "confirmado" ou "descartado". Se um achado contrariar D1.1 a D1.3, ajustar o design antes de seguir.

### D1.1 Parcelas de mesmo valor

O identificador do brapi não muda: ajustes manuais e vínculos já gravados dependem dele.

A correção é no ramo de eventos identificados de `Dom/CorporateDividendCanonicalizer.cs`. Em cada grupo `(EventId, Installment, IsJcp)`, depois de escolher a maior revisão:

- se o grupo tem mais de uma data de pagamento não nula, cada data vira um evento, em ordem de data, com parcelas "1", "2" e assim por diante;
- uma cópia sem data é descartada quando existe outra com data.

A primeira parcela mantém a chave de hoje. `LedgerReader`, `FireReference` e `LedgerQuery` passam a receber as parcelas numeradas pelo mesmo caminho. `MarketCalendarService` passa a incluir a data de pagamento no identificador do calendário quando o evento não tem identificador público.

A regra de `WithoutSettled` não muda; com as duas parcelas presentes, o resto do evento do feed zera.

Testes: duas parcelas iguais viram dois direitos pagos, e o evento do feed de valor igual à soma some; a primeira parcela mantém a chave e um ajuste manual gravado nela continua valendo; evento público com uma só data não muda; o calendário mostra as duas parcelas. Totais e contagens dos testes de replay podem mudar por este motivo; nesse caso, parar e reportar antes de aceitar.

### D1.2 Valor da época no histórico salvo

A reposição do valor pago na época já existe para coleta nova (`BrapiQuantityFactors` e `RestateFeedDividends`). Falta o histórico salvo antes dela.

- O documento de histórico ganha `restatement`, um número de versão da regra de reposição. Documento sem o campo ou com versão menor é tratado como vencido e dispara coleta, mesmo com menos de 24 horas.
- A versão só é gravada quando todas as fontes que alimentam o documento responderam. Falha do brapi não marca o documento como reposto.
- Valor salvo nunca é multiplicado no lugar: nada indica quais já foram repostos.
- O rótulo do evento de quantidade do brapi é comparado sem acento. Outros rótulos só entram depois de vistos na resposta real.
- A expiração é escalonada: no máximo os tickers que cabem no orçamento de D1.3 por reconciliação. Os demais ficam para a seguinte.

Se a resposta do brapi para a ação afetada, quando a cota permitir, mostrar que o evento de quantidade falta ou vem em outro formato, registrar em `diagnostico.md` e acrescentar aqui o uso do fator do feed sobre o valor do brapi recém-lido, nunca sobre o fator do próprio brapi.

Testes: documento sem versão é recoletado e sai reposto; documento com a versão atual é servido do cache; falha do brapi não grava a versão; rótulo com acento é aceito.

### D1.3 Brapi dentro da cota

O plano gratuito dá 1.000 requisições em 30 dias. A regra abaixo vale para qualquer plano.

- **Uma consulta por ativo por dia, no máximo.** A resposta do brapi de um ticker (proventos e eventos de quantidade) é guardada com a data da coleta. Cotação, eventos e sondagem leem do que está guardado.
- **Orçamento por reconciliação.** Um número fixo de consultas novas por reconciliação, configurável, com prioridade para o ticker em carteira há mais tempo sem resposta do brapi.
- **Falha por fonte.** O documento de histórico guarda, por fonte, a data da última resposta e a da última falha. Coleta em que o brapi falhou não conta como completa, não substitui os eventos do brapi já salvos e é a primeira da fila no dia seguinte.
- **Pausa que liga.** O cliente HTTP do brapi não espera o `Retry-After` dentro da repetição: o `429` chega ao código e liga a pausa. Com teste que passa pelo tratamento de resiliência real, não por cliente falso.
- **Formato não fica preso.** O formato sem proventos nunca é memorizado para todos os tickers: recusa de um ticker vale só para ele.
- `lastDatePrior` passa a preencher `RecordDate` do evento do brapi. `ExDate` continua como está.
- **Teto diário para toda requisição com a chave.** `BRAPI_DAILY_BUDGET`, padrão 30 por dia UTC, contado em `market/shared/usage/brapi` para valer entre instâncias. Só conta o que foi enviado, inclusive o que falhou. Sem a contagem disponível, nada é enviado.
- **Cotação, perfil e índice dividem no máximo 5 das 30** (`BRAPI_QUOTE_DAILY_BUDGET`). É um limite, não uma reserva: proventos podem usar as 30.
- **Por ativo:** cotação pelo brapi no máximo uma vez por dia; perfil no máximo uma vez a cada 7 dias, com a resposta guardada em `sources.brapiQuote` e `sources.brapiProfile` do documento de histórico.
- **Sem brapi**, a cotação usa o último preço guardado, com a data original, e o perfil usa o que está guardado. Sem nada guardado, a cotação fica ausente. Nada vira zero.

Evento do feed sem par no brapi segue D1.4.

Testes: segunda leitura no mesmo dia não chama o brapi; orçamento esgotado deixa os demais tickers para a próxima reconciliação e mantém o que estava salvo; `429` liga a pausa; recusa de formato de um ticker não muda o formato dos outros; evento do brapi sai com data de registro.

### D1.4 Data de pagamento por evidência

Um direito sem data de pagamento procura a data nesta ordem:

1. **Catálogo de evidências** (o que hoje alimenta `income-evidence`): mesmo ticker, data de elegibilidade a até 5 dias da data ex, valor por unidade a até 2%. O direito recebe a data de pagamento e o código `payment_date_evidence`.
2. **Arquivo importado**, quando aceito para o ticker: um pagamento do mesmo ticker entre a data ex e 90 dias depois, com valor líquido entre 69% e 102% do bruto esperado (a mesma faixa de `ManagementIncome`). O direito recebe só a data, com o código `reference_payment_date`. Cada pagamento do arquivo serve a um direito.

O valor do direito continua sendo quantidade vezes valor por unidade, com o imposto estimado de hoje. Com a data, o direito passa a `paid` ou `upcoming` pelas regras atuais e entra na renda do mês do pagamento. `ex_date_income` deixa de ser usado para esse direito.

O que continuar sem data segue `missing_payment`.

Testes: evento em dólar com evidência vira `paid` na data da evidência; sem evidência e com pagamento no arquivo, recebe a data do arquivo e mantém o valor calculado; pagamento do arquivo não serve a dois direitos; sem nenhuma das duas fontes, continua `missing_payment`.

### D1.5 Direitos não resolvidos sem corte

`incomeBook` ganha:

- `rightsTotal`: quantidade de direitos antes do corte.
- `unresolved`: todos os direitos em `missing_payment`, `missing_fx` ou `review`, do histórico inteiro, com os mesmos campos de `rights`, limitados a 500.

`rights` continua cortado em 500, para a tela de proventos. `fire.income.unresolved` passa a contar o histórico inteiro.

### D1.6 Preço diário de Tesouro e cripto

- **Tesouro:** `TreasuryPriceService` passa a guardar as linhas diárias do CSV do Tesouro Transparente dos títulos em carteira, e o retorno diário as usa depois do corte do arquivo de preços. O preço de venda (resgate) é o usado, como no saldo.
- **Cripto:** a extensão diária passa a incluir a classe, pela mesma fonte de candles já usada para a cotação.

O prazo de 4 s da extensão não muda. Um ticker que não coube continua carregado, com o rótulo de hoje.

Acrescentado na implementação:

- **Onde fica.** O PU diário de cada título fica em `market/shared/dailyCloses/{symbol}`, mapa nativo por data, um documento por título, de todos os títulos sem ambiguidade (dado compartilhado não depende de quem tem o título). Só os títulos do livro são lidos.
- **Desde a primeira compra.** Tesouro sem cupom e cripto que o arquivo de preços nunca cobriu usam o preço diário desde a primeira compra, não só depois do corte. Sem isso, todo o ganho desde a compra caía no primeiro dia com preço. Título com juros semestrais guarda só 370 dias e segue a regra do corte: o cupom não está no livro e viraria perda.
- **`price_basis`.** Onde o preço não alcança a compra, a passagem de custo para mercado no primeiro dia com preço entra como aporte e não como retorno. O mês leva o código `price_basis`. O ganho anterior ao primeiro preço fica no saldo e fora da rentabilidade.
- **Cripto:** candle em dólar de até 5 anos, convertido pela PTAX do dia; fim de semana usa a última PTAX publicada.

Testes: título do Tesouro com linha diária não gera `ledger_cost` nem `carried_price` em dia útil; cripto com candle diário idem.

## Onda 2 · Pendências honestas

### D2.1 Dia sem pregão e dia corrente

- `carried_price`, `ledger_cost` e `price_older_than_week` só contam dia de pregão do mercado do ativo: dia útil brasileiro para ativos em reais (`FixedIncomeYieldEngine.IsBusinessDay`), segunda a sexta para ativos em dólar, todo dia para cripto. A idade de "mais de uma semana" passa a ser medida em pregões (mais de 5).
- O dia corrente não conta para nenhum dos três, nem para `missing_cdi`, antes de existir fechamento ou CDI do dia. O mesmo vale para `carried_cdi`, `estimated_cdi` e `missingCdiDates`: só o rótulo muda, a conta do dia continua igual.
- O feriado da bolsa dos EUA conta como pregão, porque a API não tem esse calendário.

### D2.2 Comparação de proventos

`TwrPayments` passa a casar por ticker dentro de uma janela de 5 dias corridos, o mais próximo primeiro, cada pagamento uma vez. O valor casa com tolerância do maior entre R$ 0,05 e 2% para reais, e 5% para dólar, por causa do câmbio do dia do crédito. O que casa por data e não por valor é `differentAmount`; o resto, `referenceOnly` ou `bookOnly`.

A ordem é: mesmo dia e mesmo total; depois os pares em que o valor também casa, o mais próximo primeiro; por último os que casam só pela data. Assim, duas parcelas em dias vizinhos não trocam de par. O par que atravessa a virada do mês conta no mês do arquivo. Um pagamento do livro até 5 dias fora do período do arquivo pode formar par, mas não vira `bookOnly`.

### D2.3 Estimativa é estimativa

- `known_payments_only` só entra no mês que tem, para algum ativo em carteira, direito não resolvido ou coleta de proventos em falha. A regra vale para o retorno diário. A coleta em falha não diz de que mês é a lacuna, então marca todos os meses com o ativo em carteira.
- Estar no arquivo de proventos não é falha de coleta. Quando a fonte respondeu com proventos, cada linha do arquivo é confrontada com ela. Se as duas concordam, ou se o arquivo só completa a data de pagamento, não há aviso. Se o arquivo acrescenta um provento, traz outro valor ou não casa com um único evento, o aviso vale só para o mês do pagamento, e só para quem tinha posição na data de registro. Sem resposta da fonte, valem todos os meses. Decisão de 31/12/2026, depois da contagem em `validacao.md`.
- `tax` só entra quando a alíquota estimada é maior que zero.
- `income_proof`, `bank_statement` e `closed_position` saem de `estimates`. `income_proof` e `bank_statement` passam para um mapa novo, `evidence`, ao lado de `estimates`, com a mesma contagem.
- `ptax` só rotula o mês da compra convertida, no retorno diário e no resumo gerencial.
- `rdb_gross_cdi` conta um por RDB por mês, não por dia. `contract_curve` segue a mesma conta, um por papel por mês.
- Um código fica em `estimates` só se o retorno do mês puder mudar quando o dado que falta chegar. Se ele só diz de onde veio o dado, vai para `evidence`. Aprovado pelo titular em 31/12/2026, com o motivo de cada um em `proposta-avisos-restantes.md`:
  - `investidor10_payments` vai para `evidence`, com valor 1, no mês em que o arquivo importado e o livro concordam ou não têm pagamento. No mês com diferença fica em `estimates`, com a soma de `referenceOnly`, `bookOnly` e `differentAmount`.
  - `monthly_quote` vai para `evidence` quando todo plano tem a cota do fim do mês e a do fim do mês anterior. Se faltar uma, fica em `estimates`. O valor é sempre 1.
  - `rdb_gross_cdi` e `contract_curve` não contam o papel com saldo do extrato no fim do mês e no fim do mês anterior. Fim do mês é o último dia útil ou um dia depois dele.
  - Nas duas últimas, o que abriu no mês só precisa do fim do mês, e o que saiu por inteiro no mês só precisa do fim do mês anterior. O mês em andamento ainda não fechou, então continua em `estimates`.
- Mês do retorno diário sem nenhuma estimativa e sem bloqueio é `verified`. Instrumento e classe já seguem essa regra.
- `lastPtaxDate` passa a ser a última data da série da PTAX carregada, até o fim da série de retorno.

### D2.4 `income_coverage`

- A data de registro só é exigida de evento com data ex dentro de um período com posição no ativo.
- `IncomeUnavailable` deixa de ser da carteira: vira o conjunto dos tickers afetados. O ticker que o arquivo de proventos completou continua no conjunto, como antes. A regra por mês de D2.3 não entra aqui: fora do conjunto, um mês com provento e preço ajustado passaria de `income_coverage` para `unknown_basis`, que o resumo gerencial trata como sem resultado.
- Direito com data de pagamento por D1.4 não bloqueia.

Com D1.3 e D1.4, uma ação da B3 com brapi e uma ação dos EUA com evidência passam a poder limpar o bloqueio.

## Validação

Depois de cada onda publicada, uma reconciliação e a contagem abaixo, registrada em `validacao.md` só com quantidades.

| Medida | Antes | Alvo da Onda 1 | Alvo da Onda 2 |
|---|---|---|---|
| Direitos em `missing_payment` | 61 | no máximo os de data ex nos últimos 90 dias | igual |
| Ações da B3 sem evento do brapi | 6 | 0, no ritmo que a cota permitir | igual |
| Chamadas ao brapi por dia | acima da cota | no máximo uma por ativo em carteira | igual |
| Pagamentos do arquivo sem par no livro, desde 07/2024 | 65 | menos de 10 | menos de 5 |
| Meses com "preços históricos incompletos" | 76 | menor | só meses com pregão sem preço |
| Meses com "diferenças nos proventos" | 75 | menor | menos de 10 |
| Itens automáticos que são só o dia corrente | 3 grupos | 3 grupos | 0 |
