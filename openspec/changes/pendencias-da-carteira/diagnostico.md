# Diagnóstico: Pendências da carteira (tarefa 1.1)

Feito em 28/12/2026, somente leitura, sobre a `main` da API (`4a3da96`). Nenhum ticker, saldo ou valor do titular aparece aqui.

"Provado" significa reproduzido em teste sintético ou observado em chamada real. "Lido" significa visto no código, sem execução.

## 1. Parcela gêmea (P1): provado

Duas parcelas de mesma data ex e mesmo valor por unidade, com datas de pagamento diferentes, chegam inteiras ao histórico salvo. Elas se perdem na reconciliação:

1. O identificador do evento do brapi não leva a data de pagamento (`Mkt/MarketProxyService.Dividends.cs`, `ParseBrapiCashDividends`). O da B3 oficial leva, e por isso parcelas iguais da B3 não se perdem.
2. `App/ReconcilePortfolioUseCase.cs` monta o evento do domínio com `EventId = PublicEventId ?? Id` e parcela "1".
3. **Ponto decisivo:** `Dom/CorporateDividendCanonicalizer.cs`, no ramo de eventos identificados, agrupa por `(EventId, Installment, IsJcp)` e fica com o primeiro da maior revisão. As duas parcelas viram uma.
4. `WithoutSettled` abate do evento do feed só a parcela que sobrou, e o resto do feed fica como `missing_payment` no valor exato da parcela perdida.

Teste sintético (duas parcelas de 0,50, evento do feed de 1,00, 10 unidades): hoje o livro traz um direito pago e um `missing_payment` de 0,50; com o identificador distinto por data de pagamento, traz dois direitos pagos e nenhum resto.

Outros pontos com a mesma chave, lidos: `LedgerReader` (mesmo mapeamento), `MarketCalendarService` (agrupa por ticker e identificador; o calendário também perde uma parcela, provado), `FireReference` e `LedgerQuery` (chave `ticker, EventId, Installment`).

Não são pontos de perda: o dicionário de fusão da coleta, `CanonicalizeServerEvents`, `MergeCollectedHistory` e a gravação, que guarda a lista com a data de pagamento.

**Consequência para o design:** a correção sai do identificador e vai para o canonicalizador. Mudar o identificador do brapi deixaria órfãos os ajustes manuais e os vínculos já gravados.

## 2. Bonificação (P2): causa mantida como provável; formato e regra descartados

A reposição do valor pago na época entrou na API pelo PR `fix/proventos-valor-nominal`, publicado horas antes da leitura de produção que originou esta change. Há três caminhos que reproduzem o sintoma, todos reproduzidos em teste:

1. **Histórico salvo antes da correção (hipótese principal).** O histórico com menos de 24 horas é servido como está, sem saber se já foi reposto. Qualquer gravação renova a data, inclusive a dos sincronismos oficiais.
2. **Rótulo ou formato recusado em silêncio.** `BrapiQuantityFactors` ignora rótulo com acento, rótulo composto e fator em texto. Na resposta real de uma ação de controle, o rótulo veio sem acento e o fator veio como multiplicador numérico, o que enfraquece esta hipótese.
3. **Falha do brapi na coleta.** O valor antigo do brapi fica, e o do feed é reposto.

A reposição não é aplicada duas vezes e nunca roda sobre eventos salvos. A posição vendida antes da bonificação é tratada corretamente: a quantidade é a da data de registro.

**Fechamento em 30/12/2026.** A resposta foi lida para uma ação de teste do fornecedor com nove bonificações (ITUB4), não para a ação afetada. A API nova traz também o valor pago na época (`rawRate`), e os dois lados foram comparados (S5 de `brapi-fonte-principal/sondagem.md`):

- O caminho 2 está descartado para essa ação: todos os rótulos de bonificação e desdobramento vieram sem acento e com fator numérico.
- A regra atual acerta: nos 307 proventos com data de registro a partir de 30/06/2008, o valor reposto é igual ao `rawRate`, salvo arredondamento.
- Antes de junho de 2008 a regra repõe a mais (1,25 ou 2,5 vezes): o fornecedor não divide o valor pelas bonificações de 2007 e 2008, e a regra multiplica por elas. A correção é da Onda 1B de `brapi-fonte-principal`, que passa a usar o `rawRate`.
- Resta o caminho 1, histórico salvo antes da correção, por eliminação do caminho 2. O caminho 3, falha na coleta, não pode ser descartado por esta leitura.

## 3. Brapi ausente (P3): provado

A conta do brapi está no plano gratuito, com limite de 1.000 requisições em 30 dias, e o limite está esgotado. Em chamada direta com o token do servidor, a ação de teste liberada pelo plano respondeu `200`; outras quatro responderam `429` com a mensagem do limite mensal. O PR `fix/brapi-consumo-cota`, já na `main`, registra cerca de 20,7 mil chamadas em 10 dias.

Agravantes lidos no código:

- **Falha do brapi não fica registrada.** Se o feed respondeu, o resultado é guardado por 6 horas na memória e salvo como completo; o brapi só volta a ser tentado quando o documento passa de 24 horas.
- **A pausa pode não ligar.** O cliente HTTP usa o tratamento padrão de resiliência, que por padrão espera o `Retry-After` dentro da repetição. Com prazo de 3 s, a chamada seria cancelada antes de o código ver o `429`. Não testado.
- **Formato sem proventos pode ficar preso.** Um ticker recusado nos dois formatos com proventos e aceito no formato simples faz a API consultar todos sem proventos por 24 horas, renováveis.
- **Sem orçamento por reconciliação.** Cada reconciliação consulta todos os tickers do livro.

Descartado: perda do brapi para o feed na canonicalização (a ordem é B3, brapi, feed, CVM) e desvio de unit por heurística de fundo.

**Consequência para o design:** nenhuma correção de código faz a carteira caber em 1.000 chamadas por mês se cada reconciliação consultar todos os ativos. O design passa a exigir uma consulta por ativo por dia, no máximo, e o registro da falha por fonte. A troca de plano é decisão do titular.

## 4. Preço diário (P5): lido

- A extensão diária cobre ações, FIIs, ETFs e BDRs em reais e ações e ETFs em dólar. Usa só datas depois do último dia do arquivo de preços e antes de hoje, com 4 s no total.
- O CSV do Tesouro Transparente é lido pelo PU de venda, e só a última linha de cada mês é guardada. Um snapshot salvo com menos de 12 horas responde antes do download, e nesse caso não há histórico.
- O retorno diário exige o código do título idêntico ao do livro, sem a busca aproximada usada no saldo. Dois vencimentos no mesmo ano dividem o mesmo código.
- Para cripto já existe histórico diário em dólar pela fonte de candles; a classe é barrada só pelo filtro da extensão.
- A contagem de preço carregado percorre dias de calendário, por ativo, e inclui o dia corrente.

## Estado dos itens "a confirmar"

| Item | Resultado |
|---|---|
| P1 | Confirmado, com o ponto de perda identificado |
| P2 | Sintoma confirmado; causa provável é histórico salvo antes da correção. A resposta do brapi para uma ação de teste descartou o formato do rótulo |
| P3 | Confirmado: cota do plano gratuito esgotada |
| P5 | Confirmado por leitura |
