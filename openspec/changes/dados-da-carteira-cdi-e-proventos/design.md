# Desenho

## CDI do mês

`ObservedReturns.Cdi` percorre os dias úteis do período. A última data com taxa válida na série inteira separa os dois casos:

- dia sem taxa **depois** dela, a até 7 dias corridos: repete a última taxa e marca `carried_cdi`;
- dia sem taxa **antes** dela, ou a mais de 7 dias: o período fica sem valor.

O limite é o de `DailyTwr`. Sem ele, uma fonte parada geraria meses inteiros de CDI inventado.

**Diferença para `DailyTwr`.** Lá, o dia do próprio relatório sem taxa não gera marca, porque a marca vira aviso e rebaixa a qualidade do retorno. Aqui a marca só qualifica o número do CDI, e por isso aparece sempre que há taxa repetida. Ela não entra em `quality`, `estimates` nem em `input.estimate`, que falam do retorno.

**Um campo, não dois.** `cdiState` junta "estimado" e "sem dia útil" porque os dois nunca ocorrem juntos. O nome `carried_cdi` é o que `dailyTwr.months[].estimates` já usa.

**Acumulado.** Só o fim da série é estimado. Por isso, a marca do mês vale também para o `commonCdiPct` até aquele mês.

## Mês da primeira compra

O dia da compra conta, como no peso do fluxo do Modified Dietz. Na classe e na carteira vale a compra mais antiga entre os membros. Se algum ativo existia no dia 1º, o mês já era completo e o número é o mesmo de antes.

`commonPortfolioPct`, `commonCdiPct`, `windows` e `monthlyProfitability` passam a começar no mês da compra, e não no seguinte. Os acumulados dessas séries mudam quando o primeiro mês era parcial: os dois lados ganham o mesmo mês.

**Limite conhecido.** O Modified Dietz divide o resultado pelo capital médio do mês inteiro. Numa compra no meio do mês, a taxa do ativo fica em escala mensal, enquanto o CDI cobre só os dias decorridos. Exemplo: 1% ganho em metade do mês aparece perto de 2%, ao lado de meio mês de CDI. A comparação do primeiro mês favorece o ativo quando ele ganha e o prejudica quando perde. Esta mudança não altera o retorno.

## Risco

- **Mês da compra.** Já entrava na volatilidade e agora entra também no Sharpe. Só muda o Sharpe de série cuja primeira compra, no meio do mês, está na janela de 36 meses.
- **Mês com taxa repetida.** Fica fora do Sharpe até a taxa sair, como hoje. O Sharpe não tem marca para CDI estimado, e o dado chega em um ou dois dias.

## Proventos

Com o ticker fora de uma resposta `200`, conta em `empty` quem cumpre um dos dois:

- a BRAPI nunca respondeu sobre ele (regra anterior);
- a última resposta guardada não tem evento, e o histórico não tem provento de nenhuma fonte nem evento da BRAPI.

`BrapiKept.Read` recusa de propósito o texto sem `rule`, da rota antiga, porque os valores dele seguem outra regra. Para saber se a resposta era vazia, os valores não importam: `BrapiKept.IsEmpty` lê os dois formatos. Texto ausente ou ilegível não prova nada e continua em `gaps`.

`OfficialDividendCacheSyncService` reconhece o caso por `BrapiLacks`, que a coleta marca para os dois grupos.

A resposta vazia não é renovada: `answeredAt` continua com a data da última resposta de verdade. Se a BRAPI voltar a trazer o ticker, com ou sem provento, vale a resposta nova.

## Trecho do contrato para o app

Em `openspec/contracts/openapi.yaml`, ao lado de `cdiPct` em `input` e de `commonCdiPct` em `managementScope.months`:

```yaml
cdiState:
  type: string
  description: >-
    Ausente quando a taxa está publicada ou falta. carried_cdi: a última taxa publicada vale para os dias
    depois dela. no_business_day: nenhum dia útil decorrido, sem valor.
```

Sem `enum`, para um valor novo não quebrar cliente.
