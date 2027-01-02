# Design: Acompanhamento pela BRAPI (API)

Ler antes `openspec/changes/brapi-fonte-principal/estudo.md`, `referencia-brapi.md` e `sondagem.md`. Prefixos de caminho como em `brapi-fonte-principal/design.md`.

## Regras gerais

- As de `brapi-fonte-principal/design.md` e as de unidade de `brapi-fundamentos/design.md`.
- Push e aviso só levam dado público de mercado: código do ativo, preço, variação, valor por cota do provento. Nunca saldo, quantidade, resultado ou nome do titular.
- As ondas 1 a 4 só mexem nos arquivos de que são donas. Cliente BRAPI, DTOs, `access.csv`, contrato, registro e workflows novos são da Onda 0.

## Onda 0 · Contrato e rotas vazias (sozinha, depois de `brapi-fundamentos` Onda 0)

- Métodos e modelos do cliente BRAPI para: `news`, `news/market`, `stocks/earnings-calendar`, `stocks/insider-transactions`, `stocks/shareholders`, `options/expirations`, `options/analytics`, `options/iv-rank`, `futures/term-structure`.
- DTOs em `App/DTOs/FollowUpReadingsDtos.cs`.
- Rotas em `Api/Endpoints/Market/OwnershipEndpoints.cs` e `OptionsEndpoints.cs`, e `Api/Endpoints/AlertsAdminEndpoints.cs`, com classes leitoras vazias já registradas: `BrapiNewsReader`, `BrapiOwnershipReader`, `BrapiOptionsReader` (em `Infra/Market/Brapi/`), `AlertsWorker` (em `Infra/Jobs/`), `PushSender` (em `Infra/Notifications/`).
- `.github/workflows/evaluate-alerts.yml`, criado desligado (`workflow_dispatch` apenas).
- Contrato HTTP capturado e `openapi.yaml` no app. As coleções novas do Firestore entram em `firestore-contract.json` pelo app.

### Como ficou

As sete rotas novas respondem `404` com `{ reason: "not_available", error }`, sem consultar a BRAPI. A captura do contrato só ganhou itens: as rotas, os dois parâmetros de `/news` e os esquemas novos.

- `/news?feedVersion=3` já aceita `minImportance` e `eventTypes`. Valor fora da lista: `400` com `{ error, parameter, accepted }`. Até a Onda 1 responde o feed atual, com `brapi` em `coverage.unavailable`. Um item sem importância ou sem tipo não passa pelo filtro correspondente. As versões 1 e 2 ignoram os dois parâmetros e respondem como antes.
- Os campos novos de `/news` e `/calendar` só aparecem no item que os tem. Em `/macro`, `ipcaRealRatePct` e `impliedInflationPct` passam a aceitar nulo.
- `/ownership/{ticker}`, `/options/{ticker}` e `/options/{ticker}/chain` existem também em `/api/market`. A grade exige `expiration` em `AAAA-MM-DD`; `side` é opcional. Ela também traz `source`, `fetchedAt` e `reasons`, pela regra geral.
- `/admin/alerts/evaluate` aceita só o workflow `evaluate-alerts.yml` em `main`, sem agenda. Existe na API e no executor.
- `priceAlerts`, `notices` e `devices`: ver "Firestore". As regras estão no arquivo e testadas no emulador, sem publicação.

### Donos por onda

Registro, `access.csv`, contrato, cliente e DTOs não mudam nas ondas 1 a 4. Um parâmetro novo no construtor destas classes é resolvido sem tocar no registro.

| Onda | Arquivos |
|---|---|
| 1 | `Infra/Market/Brapi/BrapiNewsReader.cs`, parte de notícias de `Infra/Market/NewsAndLogoService.cs` |
| 2 | `Infra/Market/MarketCalendarService.cs`, `Infra/Market/Brapi/BrapiOwnershipReader.cs` |
| 3 | `Infra/Jobs/AlertsWorker.cs`, `Infra/Notifications/PushSender.cs`, `Infra/Persistence/Firestore/NamedAlertStore.cs`, `.github/workflows/evaluate-alerts.yml` e o teste que hoje proíbe a agenda em `tools/deploy/test_invoker.py` |
| 4 | `Infra/Market/Brapi/BrapiOptionsReader.cs`, `YieldCurves` em `Infra/Intelligence/DadosDeMercadoService.Macro.cs` e o construtor em `DadosDeMercadoService.cs` |

Cada onda retira de `FollowUpReadingsHttpTests` só o teste "ainda não preenchida" da sua rota. A Onda 1 troca ali o teste do feed sem a fonte principal, e a Onda 3 o do envio e, em `AccessTests`, o final do teste da rota de alertas.

### Desvios do plano

1. `AlertRuleType` tem também `pvp_below`, avaliado pelo P/VP e não pelo preço. A tabela da Onda 3 foi ajustada. O app compara com `<=` e `>=`.
2. `priceAlerts` tem ainda `ownerId`, `createdAt` e `updatedAt`. `notices` e `devices` levam `ownerId`, como toda coleção do titular.
3. O titular também apaga os próprios `notices`.
4. `options/analytics` não traz fechamento, ofertas, negócios nem volume. O cliente ganhou `options/chain`: são duas consultas por vencimento, com o mesmo `date`, porque a análise pode estar um pregão atrás. `bid` e `ask` vêm 0 quando não há oferta e devem sair ausentes. `theta` é por ano e `vega` por 1,00 de volatilidade.
5. Em `insider-transactions`, `credit` e `debit` não são compra e venda: incluem `Posse` e `Desligamento/saída`, e também outros títulos. A Onda 2 soma só movimentos de compra e venda de ações. 24 meses podem passar de uma página de 100.
6. `ivRank` e `ivPercentile` vêm de 0 a 1 na fonte e saem de 0 a 100 no contrato.
7. A rota de alertas aceita só a identidade do job, não o papel `admin`: a matriz tem uma política por rota. O administrador a aciona por `workflow_dispatch`.
8. Em produção o job roda no executor. O papel `http` não reserva tarefas. O executor atende uma requisição por vez, então a avaliação pode esperar a coleta oficial (até 400 s), e a publicação da API não o atualiza.
9. `DadosDeMercadoService.Macro.cs` fica em `Infra/Intelligence/`, e `yieldCurves[].provenance` é o objeto `Observation` já existente: `b3_di1` vai em `source`, com `referenceDate`.
10. `sources.brapiSubscriptions` ainda não existe no código. Sem ela, a categoria `Subscrições` fica vazia.

### Respostas reais

A sondagem com a chave rodou em 31/12/2026. O que ela confirmou está na seção de cada onda. A Onda 3 não tem consulta pendente.

### Formas

`GET /api/v1/market/news`, com `feedVersion=3`. Cada item mantém os campos atuais e ganha:

```
eventType            // earnings, dividends, guidance, mna, financing, buyback, rating, analyst,
                     // management, legal_regulatory, operations, market_move, macro, other
sentiment { label, score }     // positive, negative, neutral, mixed
importance           // 1 a 5
summary, keyPoints[]
sources[] { name, url, publishedAt }
generated            // true quando título e resumo foram escritos por IA
```

Parâmetros novos: `minImportance` (1 a 5), `eventTypes`. `source` ganha `brapi`. `feedVersion=2` continua respondendo como hoje.

`GET /api/v1/market/calendar`: itens de resultado ganham `status` (`scheduled`, `published`, `overdue`), `fiscalPeriod` e `callDate`; `confirmation` passa a ter `confirmed` e `estimated` vindos da fonte. Categoria nova `Subscrições`, com `tradingStart`, `tradingEnd`, `priceUnit`.

`GET /api/v1/market/ownership/{ticker}`:

```
ticker, companyName, source, fetchedAt, reasons[]
insiders { latestReportDate,
           months[] { month, roleGroup, direction, quantity, volumeBrl } }   // 24 meses
shareholders { referenceDate, freeFloatPct,
               holders[] { name, kind, isController, totalPct, commonPct, preferredPct },   // até 15
               holderCounts { individuals, companies, institutions } }
```

`GET /api/v1/market/options/{ticker}`:

```
ticker, referenceDate, underlyingPrice, source, fetchedAt, reasons[]
expirations[]
ivRank { date, ivPct, ivRank, ivPercentile, windowDays }
```

`GET /api/v1/market/options/{ticker}/chain?expiration=YYYY-MM-DD&side=call|put`:

```
ticker, expiration, referenceDate, underlyingPrice, source, fetchedAt, reasons[]
series[] { symbol, side, style, strike, close, bid, ask, trades, volume, openInterest,
           impliedVolatilityPct, delta, gamma, theta, vega }
```

`GET /api/v1/market/macro`: `yieldCurves[]` com `provenance.source` = `b3_di1` e `provenance.referenceDate`.

`POST /api/v1/admin/alerts/evaluate`: só o workflow `evaluate-alerts.yml`; devolve `evaluated`, `fired`, `pushed`, `failed` e, desde 01/01/2027, `considered` (inteiro, opcional: alertas ativos) e `reason` (string, opcional: só quando nenhum foi avaliado).

### Firestore

| Caminho | Quem escreve | Campos |
|---|---|---|
| `users/{uid}/priceAlerts/{id}` (existe) | app; o servidor escreve só `active`, `lastFiredAt` e `firedValue` | campos atuais (`ownerId`, `ticker`, `ruleType`, `targetValue`, `note`, `active`, `createdAt`, `updatedAt`); `ruleType` mantém `below_price`, `above_price`, `below_bazin`, `below_graham` e `pvp_below`, e ganha `day_up_pct`, `day_down_pct` e `dividend_announced`; campos novos `lastFiredAt` (timestamp) e `firedValue` (número), recusados quando vêm do app |
| `users/{uid}/notices/{id}` (novo) | servidor cria; app marca `readAt` com a hora do servidor e apaga | `ownerId`, `kind`, `ticker`, `title`, `body`, `price`, `tradedAt`, `alertId`, `createdAt`, `readAt` |
| `users/{uid}/devices/{id}` (novo) | app | exatamente `ownerId`, `token` (1 a 4.096 caracteres), `platform` (`android`, `ios`, `web`), `updatedAt` (hora do servidor) |

Os valores de `AlertRuleType` vêm de `openspec/contracts/firestore-contract.json` do app, que é a fonte. As regras em `tools/firestore/named.rules` passam a permitir ao titular: ler e apagar os próprios `notices` e alterar só `readAt`; criar, alterar e apagar os próprios `devices`; gravar os três valores novos de `ruleType`. As listas exigem filtro por `ownerId` e limite: até 200 avisos e 20 aparelhos. O titular não cria `notices` nem altera `lastFiredAt` e `firedValue`. Com casos em `tools/firestore/rules.test.cjs`.

## Onda 1 · Notícias

Dono: `Infra/Market/Brapi/BrapiNewsReader.cs` e a parte de notícias de `Infra/Market/NewsAndLogoService.cs`.

- Com `tickers`: `/api/v2/news?tickers=` em lotes de 20, `limit=50`, `includeArticle=false`. Sem `tickers`: `/api/v2/news/market`. Guardado 30 min por lote.
- Ordem: BRAPI; depois o feed atual (Google e Yahoo) para completar. Item do feed atual cujo endereço já está em `sources[].url` de um item da BRAPI é descartado.
- `Title` = `title`; `publisher` = nome da primeira fonte; `canonicalUrl` = endereço da primeira fonte; `relatedTickers` = `assets[].ticker`; `category` deriva de `eventType`.
- `article` nunca é pedido nem guardado.
- BRAPI indisponível, em pausa ou com cota de detalhe cortada: a resposta é o feed atual, com `coverage.status` dizendo que a fonte principal faltou.

Testes: item da BRAPI com duas fontes e o mesmo endereço no RSS vira um item; `minImportance=4` filtra; sem BRAPI o feed atual responde e a cobertura informa; `feedVersion=2` não muda.

Como ficou (31/12/2026):

- `feedVersion=3` lê a BRAPI e o feed ao mesmo tempo, cada um com prazo de 5 s, e devolve uma lista só, da mais nova para a mais antiga. No mesmo instante, a BRAPI vem antes. Os filtros agem depois da junção e não geram pedido novo.
- `coverage.successful` tem `brapi` quando ao menos um lote respondeu, e `coverage.unavailable` tem `brapi` quando ao menos um faltou. Com parte dos lotes, `brapi` aparece nas duas. `coverage.status` já era `partial` em toda resposta de notícias com alguma fonte, então quem diz que a principal faltou é `unavailable`.
- Só tickers da B3 são pedidos: os do catálogo guardado ou, sem catálogo, os que têm a forma de código da B3. Sem nenhum, o pedido é o do mercado.
- `category` continua nos cinco valores do contrato: `Carteira` quando a notícia cita um ticker pedido, `Macro` para o tipo `macro` e `Brasil / B3` para os demais.
- `publisher` e `canonicalUrl` vêm da primeira fonte que tem endereço, para serem sempre do mesmo veículo. `relatedTickers` ganha a outra classe da companhia quando foi ela a pedida.
- `id` é `brapi-` mais o identificador da fonte. Tipo, sentimento e importância fora do esquema saem ausentes. Endereço que não é `http` ou `https` é descartado.
- O dia da BRAPI é o de Brasília e o do feed é UTC. O pedido começa um dia antes e o corte é em UTC para as duas fontes.

Custo, na classe `detail`:

| Situação | Pedidos por dia, por instância |
|---|---|
| Sem ticker da B3, consulta contínua | 48 |
| Cada conjunto distinto de até 20 tickers, consulta contínua | 48 |
| Conjunto máximo do contrato, 105 tickers (6 lotes) | 288 |
| BRAPI falhando o dia todo, por lote | até 576: nova tentativa a cada 5 min, com uma repetição do cliente |

O lote é guardado 30 min só na memória do processo, porque o conjunto de tickers diz o que alguém tem. Outra instância, ou `from` e `to` diferentes, pede de novo. O teto diário e o corte da classe `detail` valem para tudo. O app ainda usa `feedVersion=2`, que não gera pedido.

Limites:

- A repetição só é percebida pelo endereço. Os endereços do Google são de redirecionamento (`news.google.com`) e nunca coincidem com os da BRAPI: na prática a regra tira as repetições vindas do Yahoo. Comparar pelo título da matéria citada (`sources[].title`) exige um campo que o modelo do cliente não lê, e o cliente é da Onda 0.
- Cada lote traz as 50 notícias mais novas. Em um período longo as mais antigas ficam só no feed.

### Conferido com a chave (31/12/2026)

`news.PETR4.json` e `news-market.json` trazem 50 notícias cada, sem os textos dos veículos: cada texto virou o seu tamanho e cada ticker que não é de teste virou `TEST3`. Os identificadores também, e o teste os refaz pela posição. O leitor entrega as 100, sem correção.

- Toda notícia traz título, resumo, pontos, data em UTC, tipo e importância do contrato, sentimento e ao menos uma fonte com endereço. Uma cita dez fontes.
- `article` vem nulo com `includeArticle=false`.
- Nenhum endereço é do Google ou do Yahoo, então a repetição entre as duas fontes só é percebida quando o feed traz o endereço do veículo.
- As do mercado podem não citar nenhum ativo. `assets[]` inclui índice, moeda e BDR.
- **Sem exemplo real:** notícia sem fonte, sem data ou de tipo fora do esquema; importância 1; pedido com `startDate` e `endDate`.

## Onda 2 · Agenda, administradores e acionistas

Dono: `Infra/Market/MarketCalendarService.cs` (só resultados e subscrições), `Infra/Market/Brapi/BrapiOwnershipReader.cs`.

- Resultados: `/stocks/earnings-calendar?symbols=` para os tickers do pedido, janela do pedido, guardado 6 h. O Yahoo `calendarEvents` vira reserva para o ticker que a BRAPI não trouxer.
- Item com `dateChanges` recentes mantém a data nova; a anterior vai em `title` como "antes: dd/mm".
- Subscrições: de `sources.brapiSubscriptions`, gravado por `brapi-fonte-principal` 1B.
- Administradores: `/stocks/insider-transactions`, 24 meses, somado por mês, grupo de cargo e sentido (`credit` = compra, `debit` = venda), só com movimentos de compra e venda de ações. Os números chegam como texto e são convertidos.
- Acionistas: `/stocks/shareholders`, 15 maiores por participação total.
- Guardado 7 dias em `market/shared/ownership/{ticker}`. Só ações da B3; outras classes: `404` com `not_applicable`.

Testes: data estimada e confirmada; ticker sem resposta da BRAPI cai no Yahoo; soma mensal por grupo; texto numérico inválido vira ausente, não zero.

### Onda 2 · Como ficou (31/12/2026)

**Resultados**

- Só para as ações e units do pedido, pela classe do catálogo guardado; sem o código nele, só os de final 3 a 8. FII, BDR e ativo estrangeiro seguem no Yahoo. Sem `tickers`, nada é pedido à BRAPI.
- A consulta cobre anos inteiros, de 5 anos atrás a 2 à frente, para que janelas diferentes usem a mesma resposta.
- `confirmed` só quando a fonte diz `confirmed`. Outro valor ou campo ausente sai `estimated`. Os itens do Yahoo continuam `estimated`.
- `fiscalPeriod` junta período e ano: `FY2026`, `Q12027`.
- Remarcação: vale a última mudança que chega à data atual, sem limite de idade; mudança da teleconferência não conta. O título traz o ano quando ele difere do da data nova.
- Sem data, o resultado é ignorado e o Yahoo responde por aquele ativo.

**Subscrições**

- Desvio: `sources.brapiSubscriptions` não existe, e gravá-lo mexeria em arquivos de outra onda. A agenda usa `DividendsAsync`, que já existe no cliente, com os últimos 12 meses, e lê só `subscriptions`. Os proventos dessa resposta são ignorados.
- O item fica na data de início da negociação; sem ela, na data de subscrição ou na data-com. `recordDate` é a data-com. `paymentDate` e `exDate` ficam nulos. `confirmation` é `unknown`: a fonte não informa.

**Falha.** BRAPI sem resposta, sem cota, em formato inesperado ou acima de 5 s deixa a parte nova vazia. O motivo aparece em `coverage.unavailable`, como `brapi:earnings` ou `brapi:subscriptions`, e o `status` vira `partial`. Nova tentativa em 5 minutos.

**Administradores e acionistas**

- Dois blocos, cada um com a própria hora de coleta. O que falha sai como estava, ou ausente com `not_available` em `reasons`, e é pedido de novo, sozinho, depois de 5 minutos. Sem nenhum dos dois: `404 not_available`. `fetchedAt` é o mais antigo dos blocos mostrados.
- Desvio: guardado na lista compartilhada `ownership-{ticker}`, como nas outras leituras, e não em `market/shared/ownership/{ticker}`, que exigiria método novo no repositório.
- Entram movimentos que começam por `Compra` ou `Venda`, de título que começa por `Ações`, da própria companhia. Negócio com título de controladora ou controlada fica fora.
- Um número ilegível deixa ausente a soma daquele mês, grupo e sentido. Somar o resto daria um total menor que o real.
- Até 10 páginas de 100. Acima disso, o mês mais antigo lido pode estar cortado: ele sai, e `reasons` traz `insiders_partial`. Página sem resposta descarta o bloco.
- Grupo de cargo ausente na fonte sai como `unknown`.

**Custo em pedidos (classe entre parênteses)**

| Leitura | Pedidos | Validade |
|---|---|---|
| Resultados (`Detail`) | 1 por lote de 20 ativos e página de 100 linhas; em geral 1 página com janela em um ano e 2 em dois anos | 6 h, em memória, por ativo e anos |
| Subscrições (`Events`) | 1 por lote de 20 ativos | 24 h, em memória, por ativo |
| Administradores (`Detail`) | 1 por página, até 10 | 7 dias, compartilhado |
| Acionistas (`Detail`) | 1 | 7 dias, compartilhado |

Pior caso de um pedido de agenda com o máximo de 105 ativos e janela em dois anos: 6 lotes × 2 páginas × 4 vezes ao dia + 6 = 54 pedidos por dia, por instância e por conjunto de ativos. Em `ownership`, até 11 por ativo a cada 7 dias. O cliente repete uma vez após 500, 503 ou tempo esgotado, o que pode dobrar esses números. Com a fonte fora do ar há nova tentativa a cada 5 minutos enquanto houver leitura. Em todos os casos vale o teto diário de 12.000 do `BrapiBudget`. A memória de cada instância se perde na reinicialização. Nada roda depois da resposta e não há índice novo.

### Conferido com a chave (31/12/2026)

- **Resultados.** O lote de quatro companhias trouxe 32 resultados, 16 publicados e 16 agendados, todos `confirmed`, em uma página. Há duas remarcações reais, com `field` igual a `date` e a `callDate`, e `to` coincide com a data atual. O leitor mostra a data anterior e ignora a da teleconferência. Sem correção.
- **Subscrições.** A de `MGLU3` em 2024 tem período, preço e data-com, lidos certos. `startDate` corta as subscrições: com início em 2025 a lista vem vazia. O preço é o da época, sem ajuste pelo grupamento posterior.
- **Administradores.** 24 meses de `PETR4` são 182 movimentos em 2 páginas. `movementType`: `Compra à vista`, `Compra`, `Venda à vista`, `Venda`, `Posse`, `Desligamento/saída` e empréstimo (contratação e devolução). `securityType`: `Ações`, `Debêntures`, `Opção de Venda` e `Outros`. A regra de prefixo separa certo.
- **Corrigido: volume não informado.** A fonte escreve `0.0000000000` no preço e no volume que não recebeu. Três compras de ações de `PETR4` vieram assim e saíam como R$ 0 ou reduziam a soma. O volume daquele mês, grupo e sentido passa a sair ausente; a quantidade continua. O que já está guardado muda na próxima coleta, em até 7 dias.
- **Valor estranho da fonte, mantido.** Uma compra de 4.670.000 ações a R$ 0,39, em fevereiro de 2025. Parece erro do documento, e o leitor não corrige número da fonte.
- **Acionistas.** `MGLU3` tem 9 acionistas, só com ações ordinárias, lidos certos.
- **Sem exemplo real:** data estimada, resultado `overdue`, `dateChanges` com outro campo, subscrição em aberto, companhia com mais de 10 páginas em 24 meses e o `securityType` das units.

## Onda 3 · Alertas no servidor

Dono: `Infra/Jobs/AlertsWorker.cs`, `Infra/Notifications/PushSender.cs`, `Infra/Persistence/Firestore/NamedAlertStore.cs`, `.github/workflows/evaluate-alerts.yml`.

- Precisa do titular antes de ligar: acesso de leitura e escrita da conta que roda o job (`cnt-market-worker`) ao banco nomeado e permissão de envio do FCM, os dois em `manifest-camera-vlhpf`; a API do FCM habilitada ali; a chave APNs e o par de chaves Web Push no console do Firebase, com a chave pública no app; regras publicadas; executor atualizado.
- A consulta de grupo em `priceAlerts` por `active` não depende de um índice de campo a criar pelo titular: o banco nomeado não aceita essa configuração. Ver "Banco Enterprise" na revisão abaixo.
- Agenda: `*/5 13-21 * * 1-5` (UTC), mais uma execução às `23:30` para proventos. Em dia sem pregão pelo calendário de `brapi-fonte-principal` D2.4, o job sai sem avaliar preço.
- Leitura dos alertas ativos por consulta de grupo de coleção, com trava de job (`JobReservations`). Os tickers entram nos lotes de cotação já existentes (classe `quote`); nenhuma chamada extra por alerta.
- Regras:

| Regra | Dispara quando | Depois |
|---|---|---|
| `above_price`, `below_price` | preço operacional cruza `targetValue` | `active = false`, até o titular reativar |
| `day_up_pct`, `day_down_pct` | variação do dia passa de `targetValue` | uma vez por pregão; continua ativo |
| `below_bazin`, `below_graham` | preço operacional abaixo do preço-teto guardado em `targetValue` | `active = false` |
| `pvp_below` | P/VP com o preço operacional abaixo de `targetValue` | `active = false` |
| `dividend_announced` | evento novo do ticker com anúncio posterior a `lastFiredAt` ou à criação | um aviso por evento; continua ativo |

- Só cotação `Operational = true` dispara regra de preço.
- Cada disparo grava `notices/{id}` e atualiza o alerta na mesma transação, com identificador determinístico (`{alertId}_{data ou evento}`), para não repetir.
- Push por FCM para os `devices` do titular. Token recusado como inválido é apagado. Falha de envio não desfaz o aviso gravado.
- Texto: título "PETR4 acima de R$ 40,00"; corpo "R$ 40,12 às 14:35. Cotação com 15 min de atraso." Para provento: "PETR4 anunciou JCP de R$ 0,52 por ação, pagamento em 20/03."
- Limite de 50 alertas ativos por titular; acima disso o job avalia os 50 mais antigos e grava um aviso único de limite.

Testes: cruzamento dispara uma vez; segunda execução não repete; cotação não operacional não dispara; provento novo dispara e o mesmo evento não repete; token inválido é apagado; nenhum texto contém saldo ou quantidade.

### Revisão de 31/12/2026

**Escopo.** Só Web e Android. O iOS fica fora: não há chave APNs. O envio cobre aparelhos `web` e `android` e pula, sem erro e sem apagar, o de qualquer outra plataforma. A lista de pré-requisitos acima vale sem a chave APNs.

**Banco Enterprise.** O plano dizia que a consulta de grupo exigia um índice de campo com escopo de grupo. O banco nomeado é da edição Enterprise do Firestore. O titular tentou criar a isenção pela API (`fields.patch`) e recebeu 400: "Enterprise Edition does not support updating field index configuration." Nada mudou no banco.

- O índice sai da lista do titular. No lugar entra: o primeiro disparo manual confirma que a consulta de grupo roda no banco Enterprise sem índice.
- O código não presume nem uma coisa nem outra. Se o Firestore recusar a consulta, a execução falha com `503`, o workflow fica vermelho e a mensagem inteira do Firestore vai para o registro do executor, porque ela traz o que criar.
- A documentação diz que o Enterprise consulta com ou sem índice e cobra pelos dados lidos, em blocos de 4 KiB, não pelos devolvidos. Ela não trata da consulta de grupo em particular.
- O emulador não prova esse comportamento: nele a consulta sempre passa. O teste da recusa usa um cliente simulado.

**O que o código já tinha.** Rota, política de acesso, DTOs, cliente HTTP do push, `NamedAlertStore` com a conexão, regras testadas, calendário de pregão, lotes de cotação e trava de job. Esta onda preenche as três classes e não muda a rota nem a captura do contrato HTTP.

**Quando avalia o quê.** O servidor decide pela hora, não pelo gatilho:

- Regra de preço: dia com pregão na B3 e mercado do ativo aberto.
- Provento: B3 fechada, inclusive em dia sem pregão. As execuções depois do fechamento e a das 23:30 UTC cobrem.
- Uma execução por janela de 5 minutos. Repetir na mesma janela devolve o recibo, sem reavaliar.

**Identificador do aviso**

| Regra | Identificador | Por quê |
|---|---|---|
| dispara uma vez | `{alertId}_{updatedAt em ms}` | Só com a data, um alerta reativado no mesmo dia nunca mais dispararia naquele dia |
| por pregão | `{alertId}_{AAAAMMDD}` | Uma vez por pregão |
| provento | `{alertId}_{resumo do evento}` | Um por evento |
| limite de 50 | `alerts_limit` | Um por titular |

**Desvios do plano**

1. **Memória dos proventos.** O titular pode apagar um aviso, e a mesma história de proventos é regravada por outra fonte com outro identificador. O aviso sozinho não impede a repetição. Coleção nova `users/{uid}/alertReceipts/{alertId}`, só do servidor, com `ownerId`, `events` (até 60) e `updatedAt`. Nenhuma regra a libera, então o app não a lê. O documento `alerts.limit` guarda que o aviso de limite já foi dado. O mesmo evento é mesmo tipo, data-com a até 5 dias e valor a até 2%.
2. **Corte do provento.** Vale o anúncio a partir do dia de `updatedAt` do alerta, e não de `lastFiredAt`. A fonte só dá o dia: dois proventos anunciados no mesmo dia e coletados em dias diferentes perderiam o segundo. Usar `updatedAt` evita que trocar o ativo ou reativar o alerta despeje anúncios antigos. O anúncio tem de ser dos últimos 30 dias. Evento sem data de anúncio não dispara.
3. **P/VP.** É o preço operacional dividido pelo valor patrimonial por cota ou ação já coletado. Sem esse valor, não dispara.
4. **`firedValue`** é o número comparado com o alvo: preço, variação em %, P/VP ou valor do provento. O preço da cotação fica em `price` do aviso.
5. **`failed`** soma os envios não entregues e os alertas que não puderam ser gravados. Token inválido é apagado e não conta: é rotina, e deixaria o workflow vermelho.
6. **`PushMessage`** ganhou `Ticker` e `NoticeId`, opcionais, para o toque abrir o ativo.
7. **Trava em outro banco.** A trava fica no banco da API e os alertas no banco nomeado, e não há transação entre os dois. A proteção é a transação do banco nomeado: relê o alerta e só grava se ele estiver ativo e igual ao que foi lido. Uma edição do titular no meio adia o disparo para a próxima execução.
8. **`FIREBASE_PROJECT_ID` no executor.** `tools/deploy/render_worker.py` não o levava. Sem ele o aviso é gravado e o push não sai.

**Limites conhecidos**

- O push sai depois da gravação e não é repetido. Se o processo cair entre os dois, fica só o aviso.
- `dividend_announced` só vê o que a coleta já guardou. Ativo que ninguém tem em carteira nem abriu no app não tem história guardada.
- Em feriado da B3 nenhum preço é avaliado, nem o de ativo dos EUA ou cripto. Fora da agenda, cripto também não.

**Custo por execução**

| Item | Firestore | BRAPI |
|---|---|---|
| Autorização, trava e recibo | 6 leituras e 5 gravações | 0 |
| Alertas ativos | até 5.000, em páginas de 500; mínimo 1 leitura. No Enterprise conta o que é lido, em blocos de 4 KiB: sem índice, pode incluir os alertas inativos | 0 |
| Cotações | 0, fora a cópia diária que já existe | 1 pedido por lote de 20 ativos distintos, e só com o lote vencido. A minigrafia vem junto no mesmo caminho, com validade própria |
| P/VP | até 4 por ativo, guardado 1 h | 0 |
| Proventos | 1 por ativo com alerta, e 1 por alerta com anúncio recente | 0 |
| Cada disparo | 2 leituras e 2 gravações; provento, mais 1 gravação | 0 |
| Cada titular com disparo | até 20 leituras de aparelhos e 1 contagem | 0 |

A agenda dá 109 execuções por dia útil. Cada uma deixa um recibo em `jobRuns`, com `expiresAt` sete dias depois. A remoção depende da política de TTL do banco (ver [E02](../../../docs/arquitetura/seguranca.md)).

**Por que nada foi avaliado**

| `reason` | Caso |
|---|---|
| `no_active_alerts` | Nenhum alerta ativo |
| `no_session` | Dia sem pregão na B3, e só há alertas de preço |
| `market_closed` | Dia com pregão, e o mercado dos ativos está fechado |
| `incomes_after_close` | Só há alertas de provento, que esperam o fechamento |

## Onda 4 · Opções e curva de juros

Dono: `Infra/Market/Brapi/BrapiOptionsReader.cs`, `Infra/Intelligence/DadosDeMercadoService.Macro.cs` (só `YieldCurves`).

- `/options/{ticker}`: `options/expirations` e `options/iv-rank`. Sem vencimentos: `expirations` vazio e `reasons` com `no_options`.
- `/options/{ticker}/chain`: `options/chain` para preço e negócios e `options/analytics` com `limit=500` para volatilidade e gregas, no mesmo `date`. `impliedVolatilityPct` = fração × 100. Série com `nullReason` na fonte sai com as gregas ausentes.
- Guardado até as 21:30 de Brasília do próximo pregão.
- Curva: `futures/term-structure?asset=DI1`. Cada contrato vira um ponto: `maturityMonths` pela data de vencimento, `preRatePct` = `settlementRate`, `label` pelo código do contrato. `asset=DAP` dá `ipcaRealRatePct`; `impliedInflationPct` = (1 + pré) / (1 + real) − 1, só quando há contrato de DAP com vencimento a até 3 meses do ponto de DI. Guardado 6 h.

Testes: ativo sem opções; série sem volatilidade implícita; curva ordenada por prazo; ponto sem DAP próximo fica sem inflação implícita.

### Como ficou

| Rota | Com dado | Sem dado |
|---|---|---|
| `/options/{ticker}` | `200` com vencimentos em aberto e `ivRank`; sem `ivRank`, `reasons` com `not_available` | ativo sem opções: `200`, lista vazia e `no_options`; fonte sem resposta, sem cota ou em formato inesperado: `404 not_available` |
| `/options/{ticker}/chain` | `200` com as séries por preço de exercício | ativo sem opções: `404 not_applicable`; vencimento que o ativo não tem, grade vazia ou fonte sem resposta: `404 not_available` |
| `/macro` | `yieldCurves` com um ponto por contrato de DI do último pregão | `yieldCurves` vazio ou a última curva, com `provenance.state` = `retained` |

- `referenceDate` de `/options/{ticker}` é a data de `ivRank`. `underlyingPrice` fica nulo nessa rota: nenhuma das duas consultas o traz. Na grade ele vem da análise.
- A data da grade é a da análise, pedida primeiro. A grade é pedida nessa data. Leituras de dois pregões nunca se juntam.
- `side` filtra a resposta. As duas pontas vêm da mesma consulta e do mesmo cache.
- Guardado em memória e na lista compartilhada (`options-{ticker}` e `options-{ticker}-{vencimento}`), para que outra instância ou um reinício não repita os pedidos. Uma leitura de documento por falta em memória e uma gravação por coleta. O documento de um vencimento passado não é apagado.
- `maturityMonths` é a diferença de meses de calendário entre o pregão e o vencimento, que é única por contrato mensal de DI.
- A curva entra em `/macro` depois da junção com a leitura anterior. A junção é por prazo, e o prazo de um contrato encolhe: o ponto de ontem ficaria ao lado do de hoje. O contrato de DAP só vale se for do mesmo pregão do DI.
- `DISABLED_MARKET_ADAPTERS=curve` desliga a curva.

### Custo em pedidos

| Leitura | Por consulta sem cache | Por dia |
|---|---|---|
| `/options/{ticker}` | 2; ativo sem opções, 1 | 2 por ativo; 3 se a fonte atrasar o pregão |
| `/options/{ticker}/chain` | 2 por vencimento, mais as 2 do ativo se ainda não guardadas | 2 por vencimento aberto; 4 se a fonte atrasar o pregão |
| Curva em `/macro` | 2 (`DI1` e `DAP`) | 8 por instância |

- O número de séries não muda o custo. Um ativo com 28 vencimentos, todos abertos no dia, custa 58 pedidos; com a fonte atrasada, 115.
- O cliente repete uma vez depois de `500`, `503` ou tempo esgotado, e a repetição conta: o pior caso dobra (230 nesse ativo).
- Com a fonte fora do ar, a nova tentativa espera 15 minutos. Se alguém consultar sem parar o dia todo: até 384 por vencimento e 384 pela curva, por instância.
- Não há teto diário próprio desta onda. Cerca de 100 ativos com todos os vencimentos abertos no mesmo dia chegariam ao teto de 12.000. A classe é `detail`, cortada com a cota do mês abaixo de 10%.

### Desvios do plano

1. **Preço de pregão anterior.** Na grade, a fonte repete o último negócio da série que não negociou no pregão. Na gravação de 29/12, 15 de 32 séries são de 21 a 28/12. A data de cada série existe na fonte (`series[].date`), mas não no modelo do cliente nem no contrato, que são da Onda 0. A análise trouxe exatamente as 17 séries negociadas no dia. Por isso, preço, ofertas, negócios e volume só saem na série que está na análise. Nas demais saem ausentes, com contratos em aberto. Para mostrar o último negócio com a data dele, falta um campo no contrato.
2. Sem a análise, as séries saem sem preço e com `reasons` = `not_available`. Depois de 15 minutos só a análise é pedida de novo.
3. "Até as 21:30 do próximo pregão" ganhou uma exceção. Se a fonte ainda não tiver o último pregão, a leitura é refeita ao meio-dia. Sem isso, quem consultasse às 21:31 prenderia o pregão anterior por um dia.
4. O dia sem pregão vem do calendário nacional do domínio. 24 e 31 de dezembro contam como pregão: custa uma coleta a mais e não altera a data mostrada.
5. A análise traz no máximo 500 séries por vencimento. Acima disso a resposta leva `not_available` em `reasons`, e as séries de fora saem sem preço nem gregas.

### Conferido com a chave (31/12/2026)

- **Curva.** `DI1` tem 42 contratos e `DAP` 20, todos do pregão de 30/12, com `settlementRate` em % ao ano. A curva sai com 42 pontos, 22 deles com juro real e inflação implícita. Contrato sem negócio no pregão (2 de `DI1`, 7 de `DAP`) traz a taxa de ajuste e entra. Sem correção.
- **Taxa real curta.** Os contratos de `DAP` de até 6 meses variam de 0,86% a 3,95%, e a inflação implícita desses prazos oscila junto. É o dado da fonte.
- **Ativo sem opções.** `options/expirations` responde `200` com lista vazia, `options/iv-rank` uma linha com tudo nulo e `reason: no_data`, e só `options/chain` responde `404`, com `{ error, message, code: NOT_FOUND }`. O leitor para na lista vazia, com `no_options` e um pedido. Sem correção.
- **Não conferido aqui:** o tamanho da grade inteira e a contagem "com negócio e fora da análise", que a sondagem só escreve na saída e não grava. `analytics` de ativo sem opções não foi consultado.

## Validação

O aceite comum de `brapi-fonte-principal/design.md`. Onda 3, com o pedido do titular: um alerta de teste em ativo de teste, disparo conferido em `notices` e no aparelho, registrado em `validacao.md` sem dado do titular.
