# Design: Patrimônio diário (API)

A parte do app, com as decisões D2.1 a D2.4, está na mudança de mesmo nome em `comprei-no-topo-app`.

Documento autossuficiente: quem implementa não precisa da conversa que o originou.

## Regras gerais

- Teste de aceite antes do código, na API e no app.
- Domínio puro: a série nasce em `Domain/Services/DailyTwr.cs`; gravação e rota ficam fora.
- Zero, ausente e estimado são distintos. Dia sem saldo calculável não entra na série; nunca entra como zero.
- Sem dado do titular em log, teste, documento ou PR. Testes com tickers sintéticos.
- Contrato: `openspec/contracts/openapi.yaml` e `firestore-contract.json` no app, captura na API, no mesmo ciclo.

## Onda 1 · API

### D1.1 Série no domínio

`DailyTwr` já percorre os dias e calcula, por dia, o saldo de fechamento (`close`), as compras e vendas do dia e os códigos de estimativa. Passa a devolver também `Days`:

| Campo | Significado |
|---|---|
| `date` | Dia, ISO. Só dia de calendário em que a carteira tinha posição. |
| `balanceBrl` | Saldo de fechamento do dia, depois dos ajustes de fechamento do mês quando é o último dia. |
| `netFlowBrl` | Compras menos vendas do dia, em reais. Provento recebido não é fluxo. |
| `estimated` | `true` se algum ativo com posição no dia está com `carried_price` em dia de pregão do mercado dele, `ledger_cost`, `split_cost` ou `price_older_than_week`. |
| `adjusted` | `true` no dia que recebeu `closingAdjustmentsBrl`, `bank_statement`, `position_mark` ou `price_basis`. |

Fim de semana e feriado entram só se houver fluxo; caso contrário a série pula o dia.

Invariante com teste: para todo mês, o `balanceBrl` do último dia da série é igual a `closingBalanceBrl` do mês em `dailyTwr.months`.

### D1.2 Indicadores

Calculados no domínio sobre `Days`, com fluxo neutralizado:

- **Maior patrimônio** (`wealthPeak`): maior `balanceBrl` da série, com a data e `estimated` do dia.
- **Queda máxima** (`maxDrawdown`): maior queda percentual do índice de retorno diário (o mesmo fator encadeado do TWR, não o saldo, para aporte e resgate não contarem como alta ou queda), com `peakDate`, `troughDate`, `pct` e `estimated` se pico ou fundo for dia estimado.
- **Distância do pico** (`fromPeakPct`): saldo atual sobre `wealthPeak.balanceBrl`, menos um. É a única das três medida em saldo, e o texto do app diz isso.

Mês bloqueado no retorno diário (`blockers` não vazio) interrompe o índice: a queda máxima é calculada por trecho e vale o pior trecho; `maxDrawdown.partial` fica `true`.

### D1.3 Gravação

Documento novo `/users/{userId}/consolidated/wealthDaily`, escrito na mesma transação que publica o resumo e os retornos:

- `projectionRevision`, `ownerId`, `from`, `through`;
- `days`, `balanceBrl`, `netFlowBrl`: três listas paralelas de mesmo tamanho; `days` como inteiros `yyyyMMdd`;
- `estimated` e `adjusted`: listas dos índices marcados.

Estimativa de tamanho a confirmar em teste: 2.500 dias × cerca de 30 bytes = 75 KB. Limite de aceite: 400 KB; acima disso a publicação segue sem a série e o resumo leva `wealthDailyUnavailable: true`. A série nunca impede a reconciliação.

O resumo (`consolidatedSummary`) ganha `wealthPeak`, `maxDrawdown` e `fromPeakPct`, todos opcionais.

### D1.4 Rota

`GET /api/v1/portfolio/wealth-daily?from=YYYY-MM-DD&to=YYYY-MM-DD`, política de investidor, mesmo escopo de titular de `GET /api/v1/portfolio`.

- Sem parâmetros: os últimos 370 dias.
- Resposta: `{ revision, from, through, days: [{ date, balanceBrl, netFlowBrl, estimated, adjusted }] }`.
- `revision` é a da projeção. O app descarta a série se ela for diferente da revisão da carteira que tem em mãos e pede de novo.
- Sem documento gravado: `200` com `days` vazio e `unavailable: true`. Não é erro.
- `Cache-Control: private, no-store`. Uma leitura de documento por chamada.

### D1.5 Retrocompatibilidade

Carteira reconciliada antes desta mudança não tem o documento. O app trata `unavailable` mostrando o gráfico mensal de hoje. A primeira reconciliação depois do deploy grava a série inteira.

## Achado à parte (fora desta mudança)

Na mesma conferência, o fechamento de um mês divergiu do concorrente em cerca de 2% do patrimônio, contra 0,5% a 0,7% nos demais meses. Causa encontrada: três aplicações em RDB no mesmo dia existem no concorrente e não existem no livro do CNT. O CNT só alcançou o saldo no mês seguinte, pelo saldo do extrato bancário (`bank_statement`), como ajuste de fechamento e não como aporte. Efeitos: patrimônio subavaliado no mês, aporte do período menor e retorno do mês seguinte distorcido.

A série diária tornaria esse tipo de falha visível (degrau no dia do ajuste). Corrigir a origem, isto é, por que as aplicações não chegaram ao livro e se o ajuste por extrato deveria virar aporte, é assunto de outra mudança.

## Validação

Depois de publicado e com o pedido do titular: reconciliar, conferir o invariante de D1.1 em todos os meses, comparar o maior patrimônio com a reconstrução independente (preço de fechamento por quantidade do dia) com tolerância de 1%, e registrar em `validacao.md` sem tickers nem saldos.
