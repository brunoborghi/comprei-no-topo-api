# Previdência por cotas — desenho técnico

Status: proposta, nada implementado.
Data: 2026-12-28.
Fonte: Área do Participante do IFM (`ifmprev.participante.com.br`), plano B3, lida em 2026-12-28, mais os dois PDFs que o portal exporta ("Histórico de Movimentações" e "Saldo" mensal).

Este documento não contém saldos, contribuições nem dados cadastrais pessoais. Só traz dados do plano (cotas e rentabilidade por perfil), que são iguais para todos os participantes. Valores pessoais ficam no livro do titular.

## 1. Problema

A fonte oficial da previdência é unitizada: o participante tem uma quantidade de cotas e o plano publica uma cota por perfil a cada mês. A API ignora isso.

| Ponto | Hoje | Consequência |
|---|---|---|
| Saldo | `ManualBalanceBrl` ou total aportado (`PortfolioConsolidationEngine.cs:432`) | Saldo só muda quando o usuário digita |
| Avaliação | Sem saldo manual o método vira `curve` e, sem curva, `missing_curve` (`AssetPricing.cs:21-31`) | Posição zerada |
| Rentabilidade | Saldo ÷ aportado, rotulado `twr_daily` (`PortfolioConsolidationEngine.cs:489`) | Não é TWR; não bate com o portal |
| Retorno mensal | Classe tratada como `money`: quantidade = valor em reais (`ObservedReturns.cs:181`, `:247`) | Sem preço, só `manual_history` |
| Indicadores | Soma de aportes e `participant_statement_required` (`OfficialMarketCollector.cs:310`) | Nenhum dado oficial |
| Frescor | `stale` após 1 dia (`OfficialMarketCollector.cs:298`) | Sempre desatualizado para uma cota mensal |

## 2. O que a fonte oficial entrega

### 2.1 Identificação do plano

| Campo | Valor |
|---|---|
| Entidade | Itajubá Fundo Multipatrocinado (IFM), CNPJ 00.384.261/0001-52 |
| Plano | B3, CNPB 1995001147, CNPJ 48.306.884/0001-33 |
| Perfis | B3 Conservador, B3 Moderado, B3 Agressivo desde 12/2023; antes disso, perfil único "B3" |
| Regime de IR | Campo "Opção IR" com situação própria (pode estar pendente) |

### 2.2 Estrutura do extrato

O extrato é mensal, por competência. Cada mês traz, para cada origem (Participante e Patrocinadora):

- `Saldo Anterior`: reais e cotas do mês anterior.
- `Contrib. Mês`: reais, cotas e a cotação usada.
- `Transf.PerfilAt`: par de linhas na troca de perfil, saída no perfil antigo e entrada no novo, mesmo valor em reais, cotas e cotações diferentes.
- Total da origem e total do mês em reais e cotas.

A contribuição mensal tem linhas "Básica" (participante) e "Normal" (patrocinadora). Dezembro tem linhas adicionais de 13º. O portal ainda oferece "Contribuição Esporádica" e "Aporte", que não apareceram no período lido.

### 2.3 Regras observadas

1. **Uma cota por perfil por competência.** A consulta de cota diária do portal volta vazia.
2. **A cota da competência M é o fechamento de M.** O histórico a rotula como `01/MM`, mas o PDF mensal do período 01/07 a 31/07 fecha o "Total julho" com essa mesma cota.
3. **A contribuição de M é convertida pela cota de M.** Ela entra no fechamento e não rende no próprio mês. No primeiro mês do plano o rendimento do participante é zero, embora a cota tenha variado.
4. **Troca de perfil usa as cotas de fechamento do mês.** O mês da troca ainda rende pelo perfil antigo; a contribuição desse mês já entra no perfil novo.
5. **A competência M é publicada durante M+1.** Em 28/12 a última disponível era novembro.
6. **Em 12/2023 o plano passou de perfil único para três perfis.** O saldo saiu de "B3" e entrou em "B3 Agressivo" pela mesma cota, então a série é contínua nesse ponto.
7. **As cotas são arredondadas a 4 casas por movimento.** Contribuição ÷ cota de 4 casas reproduz a quantidade que o portal mostra.

Conferência feita sobre o histórico completo (75 competências, 77 blocos): em todos os meses, saldo anterior + movimento + rendimento = saldo, e total = participante + patrocinadora. Reconstruindo as cotas só a partir do PDF, o saldo calculado difere do oficial em no máximo R$ 0,03 e a quantidade final em 0,0004 cota.

### 2.4 Série de teste (dados do plano, 2026)

Rentabilidade mensal por perfil, em %:

| Mês | Conservador | Moderado | Agressivo |
|---|---|---|---|
| jan | 1,25 | 2,67 | 3,80 |
| fev | 1,03 | 1,32 | 1,62 |
| mar | 0,94 | −0,33 | −0,71 |
| abr | 1,06 | 1,12 | 0,98 |
| mai | 1,03 | 0,24 | −0,61 |
| jun | 1,00 | 0,53 | 0,30 |
| jul | 1,20 | 1,12 | 1,23 |
| ago | 1,09 | 1,19 | 1,09 |
| set | 1,20 | 1,73 | 2,01 |
| out | 0,79 | −1,28 | −2,66 |
| nov | 1,09 | 2,41 | 3,21 |
| Acumulado | 12,32 | 11,18 | 10,58 |

Cotas lidas com precisão total:

| Perfil | Competência | Cota |
|---|---|---|
| Agressivo | 2026-05 | 46,4353774801365 |
| Agressivo | 2026-06 | 46,5765728249038 |
| Agressivo | 2026-07 | 47,1504277176889 |
| Conservador | 2026-07 | 48,476983762679 |
| Conservador | 2026-08 | 49,0049650919124 |
| Conservador | 2026-09 | 49,5929634669793 |
| Conservador | 2026-10 | 49,9855627293926 |
| Conservador | 2026-11 | 50,5319692527753 |

Critério de aceite de ponta a ponta: um participante que ficou no Agressivo de janeiro a julho e no Conservador de agosto a novembro tem TWR de 11,26% em 2026. É o número que o portal mostra como "Minha Rentabilidade" para esse caminho.

## 3. Decisões de modelo

### D1. Um ticker por perfil do plano

Cada perfil é um instrumento: `PREV-IFM-B3-CONS`, `PREV-IFM-B3-MOD`, `PREV-IFM-B3-AGR`, mais `PREV-IFM-B3` para o perfil único anterior a 12/2023 (é o ticker que já existe hoje). Classe "Previdência / Outros", moeda BRL. O formato já passa na validação de ticker privado (`PortfolioFundamentalsWorker.cs:98`) e o prefixo `PREV` já é reconhecido em `MarketProxyService.cs:27`.

Motivo: cada perfil tem cota própria. Um ticker único exigiria um fator de conversão artificial na troca de perfil.

### D2. Lançamentos em cotas

| Campo | Conteúdo |
|---|---|
| `Quantity` | Cotas compradas |
| `UnitPrice` | Cota da competência |
| `TotalBrl` | Valor em reais do extrato |
| `Type` / `Group` | `Aporte` / `Fluxo externo` |
| `Date` | Último dia da competência |
| `ExternalId` | `ifm:{cnpb}:{yyyy-MM}:{perfil}:{origem}` |

Contribuição cuja competência ainda não tem cota publicada fica como `Aporte` sem `Quantity`, marcada `pending_quote`. Ela entra no saldo pelo valor de face, sem rendimento, e é convertida em cotas quando o extrato da competência chegar. Sem isso o saldo do app ficaria um mês atrás do dinheiro já descontado em folha.

Um ativo de previdência é **unitizado** quando existe série de cotas para o ticker e todos os aportes têm `Quantity > 0` e `UnitPrice > 0`. Ativos sem isso continuam no comportamento atual (saldo manual ou curva). Não há migração forçada.

### D3. Troca de perfil como `Conversão`

Reusar o grupo `Conversão` existente: uma `Venda` no perfil antigo e uma `Compra` no novo, mesma data, mesmo `TotalBrl`.

O par é datado no **dia 1 do mês seguinte** à competência da troca, pelas cotas de fechamento dessa competência. `ConversionLedger` invalida uma conversão quando há outro lançamento do mesmo ticker no mesmo dia, e no mês da troca existe a contribuição no perfil novo. Com o par no dia seguinte, o saldo total de fim de mês é igual ao do portal e o rendimento do mês fica no perfil antigo, que é quem de fato rendeu. A única diferença para o portal é a divisão por perfil no último dia do mês: o portal já mostra tudo no perfil novo. `DailyTwr` já transfere o valor marcado entre os dois tickers (`DailyTwr.cs:100-112`) e `ConversionLedger` já carrega o custo.

`DailyTwr` exige exatamente duas pernas por dia. O extrato traz um par por origem, então o importador soma participante e patrocinadora em um único par. A troca converte 100% das duas contas, então a proporção por origem se mantém.

### D4. Aporte no fechamento não rende no dia

`DailyTwr` trata compras como fluxo de início do dia: `factor *= (close + sales + cash) / (previous + buys)`. Com o aporte e a nova cota no mesmo dia, isso dilui o retorno do mês: o resultado seria `(U·Q1 + B) / (U·Q0 + B)` em vez de `Q1/Q0`.

Regra nova, só para previdência unitizada: fluxo datado no dia de uma cota é de fim de dia.

- Fator do dia: `(close − aportes_fim_de_dia + resgates_fim_de_dia) / previous`.
- Com `previous = 0` (primeiro aporte), fator 1.
- No Dietz mensal (`ObservedReturns.cs:251`), peso zero para esses fluxos.

Alternativa descartada: datar o aporte no dia 1 do mês seguinte. Dispensa mudar o motor, mas o saldo de fim de mês do app ficaria sempre abaixo do portal pelo valor da contribuição.

### D5. Série de cotas no escopo do titular

A cota é dado do plano, mas chega pelo extrato do participante e o ticker é do titular. Ela fica em armazenamento do titular e entra no contexto de consolidação só para ele, junto de `DailyBrlPrices`, na chave `(ticker, último dia da competência)`.

Alternativa descartada: estender o manifesto de `TwrPrivateRelease` (como `BankMarks`). Ele é fixado por hash em variável de ambiente; uma fonte que muda todo mês exigiria um deploy por mês.

Nova coleção no Firestore exige mudança em `openspec/contracts/firestore-contract.json` do app antes do código.

### D6. Origem da contribuição

Campo novo e opcional em `PortfolioTransaction`: `ContributionOrigin` (`participant` | `sponsor`). Nulo para todo o resto.

- Não entra em `TwrPrivateRelease.Digest`. Não altera valor nem cotas, e incluí-lo mudaria o hash de todos os lançamentos existentes.
- Custo e TWR continuam sobre o total. A origem alimenta só métricas de atribuição (seção 4.5).

Alternativa descartada: derivar a origem do `ExternalId`. Semântica em identificador quebra em lançamento manual.

### D7. Cadastro do plano

`CustomProduct` já tem `Institution`, `Category` e `TaxRegime`. Acrescentar campos opcionais: `PlanId` (CNPB), `PlanProfile`, `JoinedAt`, `TaxOptionStatus` (`definida` | `pendente`). Um `CustomProduct` por ticker de perfil, todos com o mesmo `PlanId`, para respeitar a regra de um contrato por ticker (`PortfolioUseCases.cs:665`).

`CurveType` e `RateValue` não se aplicam; o produto unitizado usa `CurveType = "quota"` e `RateValue = 0`, e `AssetPricing.Valid` não é chamado para ele.

## 4. Mudanças por componente

### 4.1 Avaliação (`AssetPricing`, `PortfolioConsolidationEngine`)

- Novo método de preço `plan_quote`.
- Saldo = cotas × última cota com data ≤ data-base. `Pricing.AsOf` = data da cota.
- Sem cota: `reason = "missing_quote"`.
- Cota mais antiga que duas competências: saldo mantido, `EstimatedAfter` = data da cota.
- Saldo manual continua válido para ativos não unitizados. Em ativo unitizado, um saldo manual com data posterior à última cota é ignorado e sinalizado (`manual_superseded`), para não misturar bases.
- `ProfitabilityMethod` passa a refletir o método real em vez de `twr_daily` fixo.

### 4.2 Retorno mensal (`ObservedReturns`)

- Previdência unitizada sai do ramo `money`: quantidade é cota, não reais.
- Saldo do mês = quantidade × cota da competência, `source = "plan_quote"`.
- Mês sem cota fica `missing`, sem interpolar.
- `eventsKnown` verdadeiro: não há proventos.

### 4.3 TWR diário (`DailyTwr`)

- Regra de fim de dia de D4.
- Entre duas cotas o valor é carregado. Hoje isso gera `carried_price` e `price_older_than_week` todos os dias; para previdência unitizada, trocar por um único indicador `monthly_quote` por mês.
- Conversão: sem mudança além do par único de D3.

### 4.4 Importação do extrato

#### Arquivos do portal

| Arquivo | Conteúdo | Uso |
|---|---|---|
| Histórico de Movimentações (PDF, um arquivo para todo o período) | Por competência e perfil: cota (4 casas), rentabilidade da cota (%), e por origem o movimento, o rendimento e o saldo em reais | Fonte principal: carga inicial e atualização mensal |
| Saldo mensal (PDF, um por competência) | Saldo anterior, movimentos por origem com cotas e cota, saldo final por conta com cotas | Conferência da quantidade de cotas |

O histórico não traz quantidade de cotas nem a linha de transferência entre perfis. As duas são derivadas (abaixo). Ele também não separa a contribuição de 13º: dezembro vem com um movimento único.

#### Leitura

- A extração de texto não é estável entre bibliotecas: uma devolve as colunas na ordem visual, outra devolve os três valores de cada linha colados e em ordem inversa. O parser lê **palavras com posição** e atribui cada valor à coluna pela coordenada horizontal, não pela ordem do texto.
- Um bloco é um cabeçalho (data `01/MM/AAAA`, perfil, cota, rentabilidade) seguido de três linhas: Participante, Patrocinadora, Total.
- Percentual negativo vem entre parênteses, `(0,61)`. Valor negativo em reais vem com sinal, `-204,45`.
- O CNPB aparece com formatações diferentes (`19.950.011-47`, `019.950.011-47`). Normalizar para dígitos sem zeros à esquerda.
- O backend não tem biblioteca de PDF. Opção recomendada: PdfPig na camada de infraestrutura só para extrair palavras e posições; o parser em si é função pura sobre essa lista, testável sem PDF.
- Os PDFs trazem nome, CPF e matrícula no cabeçalho. O parser descarta tudo fora da tabela e do bloco do plano; nada disso é gravado nem registrado em log, e o arquivo não é armazenado.

#### Derivação

- **Cotas de um aporte:** movimento ÷ cota, arredondado a 4 casas.
- **Troca de perfil:** competência com dois blocos, um deles com movimento e saldo zerados. O valor transferido por origem é o saldo anterior do perfil antigo mais o rendimento do mês. Gera um único par `Conversão` com a soma das duas origens (D3).
- **Marca oficial:** o saldo de cada bloco é gravado como marca da competência. A avaliação usa cotas × cota e, quando há marca na mesma data dentro da tolerância, adota o saldo oficial, como já acontece com `bank_statement`.

#### Conciliação

Por competência e origem, antes de gravar:

| Verificação | Tolerância |
|---|---|
| saldo anterior + movimento + rendimento = saldo | R$ 0,01 |
| participante + patrocinadora = total | R$ 0,01 |
| saldo anterior × variação da cota = rendimento | R$ 0,10 |
| cotas acumuladas × cota = saldo | R$ 0,10 |
| cotas finais = cotas do PDF mensal, quando enviado | 0,001 cota |

Divergência acima da tolerância bloqueia a competência e as seguintes, com relatório do que não fechou.

#### Gravação

- `ExternalId` determinístico: reimportar o histórico não duplica nem altera competências já gravadas.
- Competência já gravada com valores diferentes é conflito, não sobrescrita silenciosa.
- Bloco com formato não reconhecido (por exemplo, resgate, portabilidade ou movimento negativo) bloqueia a competência com `unsupported_movement`. Esses casos não existem no histórico lido e entram no parser quando houver um exemplo real.

### 4.5 Indicadores e atribuição (`OfficialMarketCollector`)

Substituir `participant_statement_required` por:

| Indicador | Origem |
|---|---|
| `quota`, `quotaDate` | Última cota do perfil atual |
| `units`, `balance` | Livro × cota |
| `contributionsParticipant`, `contributionsSponsor` | Soma dos aportes por origem |
| `returnYtd`, `returnSinceInception` | TWR encadeado pelas cotas |
| `ownMoneyMultiple` | Saldo ÷ contribuições do participante |

`ownMoneyMultiple` é métrica de atribuição, não de rentabilidade, e aparece separada do TWR. O saldo da patrocinadora deve ser exibido com a ressalva "sujeito ao regulamento" até a regra de resgate estar confirmada (seção 8).

### 4.6 Frescor

Para previdência unitizada, a regra de 1 dia não se aplica. O ativo fica `statement_stale` quando a última competência importada é anterior a dois meses antes do mês corrente. Em 28/12 isso aceita novembro; em 05/01 ainda aceita novembro; em 01/02 exige dezembro.

### 4.7 Imposto e incentivo fiscal

Fase posterior, sempre como estimativa.

- **Saldo líquido.** Em plano fechado o IR incide sobre o valor resgatado, não só sobre o ganho. Com a opção pendente, mostrar dois cenários: progressivo (15% na fonte como antecipação, ajuste na declaração) e regressivo (alíquota por lote conforme o prazo, de 35% a 10%). `EstimatedIrBrl` fica nulo enquanto a opção estiver pendente.
- **Incentivo fiscal.** Soma das contribuições do participante no ano-calendário. O teto de 12% só é calculado se o usuário informar a renda tributável anual; o app não lê nem guarda salário do portal. O "Informe de Contribuição" anual é o documento de conferência.

### 4.8 Estado das fases 1 e 2 na `main`

Implementado sobre a `main` de 28/12/2026:

| Peça | Onde |
|---|---|
| Avaliação, retorno mensal e TWR diário por cota (fase 1) | `PlanQuotes`, `AssetPricing`, `PortfolioConsolidationEngine`, `ObservedReturns`, `DailyTwr` |
| Leitor por posição | `IfmStatementParser` (função pura sobre palavras); `PdfStatementReader` (PdfPig 0.1.16) só extrai palavras e coordenadas |
| Derivação e conciliação | `PlanStatementImport.Build` (sem nome de emissor) |
| Regra de aceite das cotas | `PlanQuoteBook.Accept` |
| Prévia | `POST /api/v1/portfolio/statements/preview`, corpo `application/pdf` (até 5 MB), `portfolio:read`. Não grava |

Regras que mudaram em relação ao texto acima:

- **Um lançamento por origem.** Cada competência gera um `Aporte` do participante e um da patrocinadora, com `ExternalId` `ifm:{cnpb}:{yyyy-MM}:{ticker}:{origem}`. A origem fica em `Notes` até existir `contributionOrigin` (fase 3).
- **Cotas só valem para livro em cotas.** Uma cota é ignorada para um ticker enquanto houver lançamento com quantidade cujo preço unitário não seja a cota da data. Assim os lançamentos antigos em reais continuam com a avaliação anterior.
- **Lançamentos antigos impedem a gravação.** Se existir lançamento do plano sem `ExternalId` `ifm:`, a prévia traz `legacy_rows`. A migração da seção 9 vem antes.
- **Lançamento já gravado com valor diferente** gera `recorded_conflict`.
- **Tolerâncias proporcionais.** As verificações de rendimento e de cotas × cota usam o maior entre R$ 0,10 e 0,0005% do saldo, porque a cota impressa tem 4 casas.
- **Verificações extras.** Competência ausente (`missing_month`) e rentabilidade da cota diferente da variação entre cotas (`quote_mismatch`, 0,011 p.p.).
- **Sem expressões regulares geradas na camada de aplicação.** Elas leem configuração do host, o que a fronteira da camada proíbe.

Leitura nova: a prévia faz uma leitura completa do livro do titular (`ReadCompleteAsync`) por chamada, sob demanda do usuário, sem índice novo e sem execução após a resposta. O PDF é lido em memória e descartado.

Fora desta entrega:

- **Armazenamento das cotas e gravação do extrato.** Existiam na versão escrita sobre a branch antiga, com as cotas gravadas fora da transação do livro. A `main` exige alteração e recibo atômicos, um escritor financeiro por titular e teste com emulador. Serão desenhados junto com a operação de troca da migração (seção 9.3), para que cotas e lançamentos entrem na mesma revisão. Até lá nenhuma cota chega ao contexto em produção, e a avaliação atual não muda.
- Marca oficial do saldo por competência (a avaliação usa cotas × cota; no histórico real a diferença para o saldo oficial é de R$ 0,02).
- Conferência com o PDF de saldo mensal.
- Série mensal por instrumento (`ObservedReturns`): o primeiro mês de cada perfil fica `nonpositive_base` e o mês da conversão fica `conversion_basis`. O TWR diário, que é a medida principal, não tem lacunas.
- OpenSpec do Flutter: a rota de prévia e os cinco esquemas (`StatementPreview`, `StatementMonth`, `StatementRow`, `StatementQuote`, `StatementIssue`) ainda não foram revistos lá.

### 4.9 Desenho da gravação na `main`

Lido no código da `main` em 28/12/2026. Só a etapa 1 da ordem sugerida está implementada.

#### Estado da etapa 1 (implementada)

- `planQuotes` entrou em `Collections`: as cotas são lidas na transação do livro, entram no token de leitura e na verificação de titular. Um documento inválido recusa a leitura inteira, como um lançamento inválido.
- `PortfolioSnapshot.PlanQuotes` existe e não é publicado (`JsonIgnore`). O contrato de rotas não mudou.
- `PlanQuoteBook.Attach` leva as cotas ao contexto em nove pontos: adicionar, excluir, importar lote, importar carteira, reconciliar, alterar avaliação, leitura sem projeção, leitura do extrato (`MarketEvidenceReader`) e `WealthHistoryBackfill`.
- `OfficialMarketCollector` não foi alterado: ele só usa as marcas bancárias do contexto. Os indicadores da previdência por cota são da fase 3.
- Testes em `PlanQuoteBookTests`: um por ponto, mais o anexo e o mapeamento do documento. Sem teste próprio: `WealthHistoryBackfill`.
- Nenhuma rota grava cotas, então nenhum titular tem documento em `planQuotes` e nenhum número muda.

- **Leitura condicional.** A coleção só é consultada quando o documento `consolidated/revision` traz `planQuotes: true`. Ler sempre custava uma consulta a mais em toda abertura de carteira, e a comparação de carga recusou (5 consultas onde o limite é 4). É o mesmo padrão do histórico de retornos. Toda publicação regrava o documento de revisão e preserva a marca. A gravação do extrato (etapa 2) é quem a liga.
- Um documento em `planQuotes` sem a marca é ignorado e não altera nenhum cálculo.

Verificação com o Firestore Emulator 1.23.0 (28/12/2026): suítes Layout, Identity, Recovery, Operations, Fiscal, Fundamentals e Workload, 52 testes, todos passam, e a comparação de carga fecha com os limites atuais. O teste novo `PlanQuoteStoreTests` (Operations) cobre: sem marca não lê; com marca lê e avalia pela cota; a marca sobrevive à publicação; cota alterada por fora invalida a publicação pendente; documento de outro titular recusa a leitura.

Não feito na etapa 1:

- **Suítes Rules e Authority** não rodaram nessa data. Feito em 29/12/2026 (ver "Autorização das rotas de extrato").
- **Reset e restauração** não cobriam `planQuotes` nem a marca. Feito na etapa 4.
- `WealthHistoryBackfill` recebe as cotas, sem teste próprio.

#### Estado da etapa 2 (implementada)

- `DailyLedger.Replace` remove e inclui no mesmo passo: cada dia afetado é remontado a partir do que foi lido e cada documento é gravado uma vez.
- Porta `IPlanLedger.ReplaceAsync(basis, PlanLedgerChange(Removals, Additions, Quotes), ...)`, implementada no mesmo caminho de `CommitAsync` (`PublishAsync`): recibo, releitura do livro na transação, revisão e token, projeção e índice de dias. O recibo é obrigatório e tem ação `plan_statement`; um comando comum não aceita esse recibo, nem a troca aceita outro.
- As cotas são gravadas na mesma transação, um documento por ticker, e a marca `planQuotes` é ligada. Uma cota já gravada com outro valor recusa a troca.
- A troca recusa, sem gravar: remoção de lançamento que não existe, remoção repetida, identificador novo já usado e cota de outro titular.
- `ImportStatementUseCase` e `POST /api/v1/portfolio/statements/import` (`portfolio:write`, corpo `application/pdf`). Exigem `Idempotency-Key` e `X-Expected-Revision`. A tentativa é assinada com o SHA-256 do arquivo: a mesma chave com outro PDF é recusada, e a repetição devolve o recibo. Só grava o que a prévia mostra como novo; extrato que não concilia devolve 409 com a prévia. Respeita `Portfolio:PauseImports` e `Portfolio:PauseTransactions`.
- A prévia e a gravação acusam `quote_conflict` quando o extrato traz, para um mês já gravado, uma cota diferente.
- A trava de lançamentos antigos (`legacy_rows`) passou a valer para todos os perfis do plano, e não só para os tickers presentes no extrato lido. Um teste mostrou que um extrato iniciado depois de 12/2023 gravaria ao lado dos lançamentos em reais de `PREV-IFM-B3`.
- Na etapa 2 as remoções só eram usadas pelos testes e a rota gravava apenas no modo de acréscimo. A etapa 3, abaixo, acrescentou o modo de migração.

Testes: `ImportStatementTests` (unidade) e `PlanLedgerTests` (emulador, nos dois formatos de livro: um documento por lançamento e blocos diários).

#### Estado da etapa 3 (implementada, nada executado em dados reais)

**Modo de migração.** `?mode=migrate` nas duas rotas de extrato. Sem o parâmetro, ou com `append`, vale o comportamento da etapa 2; outro valor devolve 400 `unknown_mode`. O modo entra na assinatura da tentativa, junto com a fonte e o hash do arquivo.

- A prévia passa a trazer `swap` quando o extrato toma o lugar de lançamentos do livro: os identificadores removidos, os aportes pendentes que serão criados e a soma dos aportes antes e depois. Sem troca, `swap` é nulo.
- Saem todos os lançamentos do plano que não vieram do extrato, em qualquer perfil. Só aportes (`Compra` ou `Aporte`) podem ser trocados; qualquer outro tipo recusa com `legacy_unsupported`.
- A soma por ano dos lançamentos até a última competência conciliada precisa ser igual à soma dos aportes do extrato, com R$ 0,05 de tolerância por ano. Diferença recusa com `migration_mismatch` no ano.
- A gravação recalcula o livro antigo e o novo com os mesmos dados de mercado e exige quantidade, saldo e custo iguais em toda posição fora do plano. Diferença recusa com `other_assets_changed`.
- A revisão é a da prévia (`X-Expected-Revision`), como na etapa 2.

**Aporte pendente.** O lançamento posterior à última competência conciliada vira um `Aporte` sem quantidade no perfil atual, um por mês, com identificador `{fonte}:{plano}:{aaaa-mm}:pendente`. Ele entra no saldo pelo valor de face. Quando um extrato concilia essa competência, a gravação comum (sem `migrate`) remove o pendente e grava os aportes oficiais na mesma revisão.

**Contribuição lançada com atraso (30/12/2026).** A prévia sobre o livro real recusou a troca: a contribuição da última competência publicada estava lançada no dia 1 do mês seguinte, então faltava no ano fechado e entraria de novo dentro do aporte pendente. Regra: se falta dinheiro no ano da última competência e um lançamento do mês seguinte tem exatamente esse valor (tolerância de R$ 0,05), ele conta como contribuição do extrato e sai na troca; só o restante vira pendente. Vale para um lançamento só, o mais antigo, e só do mês imediatamente seguinte, inclusive na virada do ano. Outro valor, dois lançamentos que somem a falta ou um lançamento dois meses depois continuam recusados com `migration_mismatch`. Limite: um livro sem a contribuição do último mês e com a do mês seguinte no mesmo valor é lido como atraso; a soma total continua igual à do extrato, e a contribuição do mês corrente fica fora do saldo até a competência sair. Testes em `MigrateStatementTests`.

**Cópia e reversão.** Na migração, os lançamentos removidos são copiados para `users/{uid}/planMigrations/{operação}`, na mesma transação da troca, fora do livro auditado. `POST /api/v1/portfolio/statements/migrations/{id}/revert` (`portfolio:write`, `Idempotency-Key` e `X-Expected-Revision`) remove os lançamentos do plano com o prefixo da migração e recria os originais, com os mesmos identificadores e as mesmas datas de criação. As cotas ficam gravadas e não avaliam nada sem lançamentos em cotas. A segunda reversão é recusada.

**Proteção.** Lançamento manual, importação de carteira e importação em lotes recusam, em ticker que está em cotas, qualquer lançamento que não esteja na cota gravada do dia. Um ticker que só tem cotas guardadas, depois de uma reversão, volta a aceitar reais.

Diferenças em relação ao plano da seção 9.3:

- A trava "identificador `inv10:`" não foi implementada. A troca vale para qualquer lançamento do plano fora do extrato, inclusive manual, e a conferência é a soma por ano. Amarrar a um prefixo prenderia a regra a um importador.
- A simulação devolve o que sai, o que entra e as somas. A tabela de saldo e rentabilidade antes e depois não é devolvida.
- A reversão desfaz também os meses gravados depois da migração, porque remove pelo prefixo do plano.
- Não há como lançar um aporte pendente à mão: a proteção recusa. O pendente só nasce na migração. Depois dela, a contribuição do mês corrente fica fora do saldo até o extrato sair.
- A cópia não expira. Reset e restauração passaram a cobri-la na etapa 4.
- A cópia fica em um documento, sem divisão. A etapa 4 limitou seu tamanho a 400 KB.

Testes: `MigrateStatementTests` (unidade, dez mutações detectadas) e `PlanMigrationTests` (emulador, nos dois formatos de livro: 76 lançamentos mensais de 09/2020 a 12/2026 trocados por 150 aportes, 1 pendente e 75 cotas em uma transação, e revertidos). O teste no emulador mostrou que a cópia perdia a data de criação dos lançamentos, que desempata a ordem no mesmo dia; a cópia e a restauração passaram a preservá-la.

Sem teste: recusa `other_assets_changed` (nenhum cenário a provoca), regras do Firestore para `planMigrations`, e um extrato real. O livro sintético tem um perfil só; a troca de perfil com lançamentos antigos está coberta apenas na conciliação.

#### Estado da etapa 4 (implementada, nada executado em dados reais)

O reset, a restauração e a exportação passam a tratar as cotas e a cópia da migração como parte da carteira.

| Operação | Antes | Agora |
|---|---|---|
| Reset | Apagava lançamentos, posições, produtos, eventos e projeção. Cotas e cópias de migração ficavam para trás | Copia e apaga também `planQuotes` e `planMigrations`, e retira a marca que faz toda abertura ler cotas |
| Restauração | Devolvia o livro em cotas sem conferir as cotas | Recria cotas e cópias a partir da cópia verificada, e recoloca a marca. A reversão da migração continua possível depois |
| Exportação JSON | Não levava as cotas: o campo é omitido de toda serialização do livro | O arquivo ganha `planQuotes` (ticker, dia, cota) quando o livro tem cotas. Sem cotas, o arquivo é idêntico ao anterior. O CSV não muda |
| Importação de carteira | Não leva cotas | Continua sem levar. O extrato do plano as devolve (ver abaixo) |

Como ficou:

- `ResetGroups` ganhou `planQuotes` e `planMigrations`. As cotas já faziam parte do livro auditado. As cópias de migração continuam fora dele: só o reset e a restauração as leem (`ReadBookAsync(copies: true)`), na mesma transação do livro, e as demais aberturas não ganham leitura.
- **Cópias antigas continuam válidas.** A validação aceita a cópia de reset com os cinco contadores anteriores. Um livro sem plano grava a cópia exatamente no formato anterior, então a versão anterior do serviço ainda a restaura. Uma cópia de um livro com plano só é restaurada por esta versão.
- **Restauração não sobrescreve.** Uma cota ou cópia gravada depois do reset bloqueia a restauração, como já acontece com um lançamento.
- **Limite da cópia de migração.** A cópia vira uma linha da cópia de reset, que aceita até 600 KB por linha. A migração recusa a troca quando a cópia passaria de 400 KB (cerca de 1.500 lançamentos comuns) e nada é gravado. Isso substitui o limite de 1 MiB citado na etapa 3.
- **Contadores.** `deletedCounts` e os contadores do estado do reset ganham as chaves `planQuotes` e `planMigrations`. São chaves novas em um mapa já existente; o esquema do contrato não muda.

Custo: uma consulta a mais (`planMigrations`) e um documento por migração feita em cada leitura do livro feita pelo reset (três) e pela restauração (duas). Nas outras leituras, nada muda. Sem índice novo.

Decisões que diferem do desenho inicial:

- **A importação de carteira não aceita cotas.** Aceitá-las abriria um caminho para o cliente informar cotas, que hoje só entram por um extrato lido pelo serviço e nunca mudam depois de gravadas. Uma carteira exportada e reimportada em um livro vazio entra com os aportes em unidades e os identificadores do extrato, avaliada pela regra antiga; a importação do extrato do plano reconhece os aportes, grava só as cotas e a avaliação por cota volta.
- **A exportação leva as cotas, não a cópia da migração.** A cópia é o que permite desfazer a troca, não é dado da carteira. Ela acompanha o reset e a restauração.
- **A cópia da migração continua sem prazo.** Ela só sai com um reset.

Testes: `PlanResetTests` (emulador, nos dois formatos de livro: reset e restauração de um livro migrado com 75 cotas e a cópia, cota ou cópia intrusa bloqueando a restauração, reversão da migração depois da restauração; cópia de livro sem plano no formato anterior; migração recusada pelo limite da cópia) e `ImportStatementTests` (exportação com cotas, exportação sem plano inalterada, e o caminho exportar, importar em livro vazio e reimportar o extrato, que devolve cotas, quantidade e saldo iguais). Oito mutações nas regras de reset e restauração, todas detectadas; uma só depois de o teste exigir que a restauração seja recusada antes de gravar.

Sem teste: reset interrompido no meio com cotas (os testes de interrupção existentes usam livros sem plano), manutenção autônoma retomando uma transferência com cotas, e a restauração por uma versão anterior do serviço (deduzida do formato igual, não ensaiada).

#### Autorização das rotas de extrato (testada)

`StatementHttpTests`, sobre o serviço inteiro em memória, com as três rotas (`preview`, `import` e `migrations/{id}/revert`):

| Cenário | Resposta |
|---|---|
| Sem credencial, ou credencial expirada | 401 |
| E-mail fora da lista de investidores | 403 |
| Escopo sem relação com a carteira (`market:read`) | 403 |
| Só `portfolio:read` | prévia 200; gravação e reversão 403 |
| `?ownerId=` de outra pessoa | 403 |
| Conta revogada, com credencial ainda válida | gravação e reversão 403 `ACCESS_REVOKED`; prévia 200 |
| Consulta da conta indisponível | gravação e reversão 503 `IDENTITY_UNAVAILABLE`; prévia 200 |
| `mode` ou `source` desconhecido, ou corpo que não é PDF | 400 com o código |
| Gravação ou reversão sem chave, ou com chave sem revisão | 428 |
| Revisão diferente da do livro | 409 |
| Reversão de operação inexistente ou com identificador inválido | 404 |
| `Portfolio:PauseImports` ligado | gravação e reversão 503; prévia 200 |

Em toda recusa por credencial ou escopo o livro não é lido, e em nenhuma recusa algo é gravado. O titular gravado vem do token. As respostas saem com `no-store` e sem a assinatura do recibo.

Com emulador (`StatementOwnerTests`, suíte Identity): um investidor migra o plano; o outro recebe 404 ao tentar desfazer e ao consultar a operação, importa o mesmo arquivo com a mesma chave no próprio livro sem tocar no do primeiro, e não enxerga a cópia. O dono com escopo só de leitura recebe 403. O dono desfaz e recupera os lançamentos originais.

**Por que a suíte Identity.** Com esse teste na suíte Operations, os testes antigos que disputam duas gravações no mesmo livro (`ValuationRaceAndLegacyChangesFenceEveryPublication`, `LocalEmulatorConcurrentCommitAndRestart`, `ProductIsAtomicPrivateAndTradableOnAnotherDevice`) responderam 500 em cerca de 6% das execuções da suíte (11 em cerca de 180). A exceção é do emulador: `Aborted: Transaction lock timeout`, na leitura do livro dentro da transação de gravação. Sem o teste, 31 execuções da suíte na branch e 62 na `main` não falharam. Trocar de classe, rodar em série com os testes do plano e reduzir o livro de 76 para 7 lançamentos não mudou a taxa. Na suíte Identity o teste tem um emulador próprio; 12 execuções passaram.

**Causa (29/12/2026).** O SDK .NET repete a transação só quando o aborto vem no commit. Quando uma leitura dentro da transação perde a trava, o erro `Aborted` sobe sem repetição e saía como 500. Uma transação isolada que lança `Aborted` no retorno é chamada uma única vez; a mesma disputa repetida com carga ao lado deu 500 em 3 de 90 rodadas, e em nenhuma sem carga. O teste novo só aumentava a carga no emulador; o defeito é do serviço e vale para o Firestore real, que também aborta leituras em disputa. Correção: a transação de gravação (`PublishAsync`) roda de novo, até 3 vezes, quando o erro é `Aborted`. Nada foi gravado nesse ponto, e a revisão e o recibo são conferidos de novo na nova transação. Com a correção, 150 rodadas com carga não deram 500, com 2 leituras abortadas no registro do emulador.

**Demais transações e resposta esgotada (29/12/2026).** A repetição saiu de `PublishAsync` e virou o único lugar que abre transações, `ContendedTransactions.RunContendedAsync`. O verificador de arquitetura recusa `RunTransactionAsync` em qualquer outro arquivo de `src`. Regras: até 3 tentativas, só para `Aborted` em leitura dentro do retorno, sem repetir pedido cancelado nem outro erro. Um commit abortado não ganha tentativas novas, porque o SDK já fez as 5 dele.

As transações foram revistas uma a uma e todas repetem; nenhuma ficou de fora. Em cada uma, o retorno só altera a própria transação e relê o que a protege:

| Transações | O que impede efeito dobrado |
|---|---|
| Leitura completa, resumo, posições, página do extrato, conferência da cópia | Não gravam |
| Gravação, histórico, metas, ajustes fiscais | Revisão e marca de leitura conferidas de novo; o recibo só é criado se não existir |
| Cancelamento de operação | Devolve o recibo que já existir |
| Reset, restauração, conversão de layout, expurgo | Cursor, selo e trava relidos do documento |
| Reserva, etapa e conclusão de rotinas; indicadores, séries, fluxo e proventos | Geração e token da reserva, cursor da etapa ou versão do documento |
| Contagem da brapi, código OAuth | O contador e o código são lidos na mesma transação que os altera |

Fora da transação, o retorno só suspende o cache de abertura (repetir não muda nada) e chama o medidor de tempo usado nos testes. Gravações sem transação (criação direta, lotes) continuam sem repetição: não leem sob trava e não têm revisão que as proteja.

Esgotadas as tentativas, `Aborted` vira `FirestoreUnavailableException`, com texto fixo. As rotas da carteira respondem 503 com `{ "error": "Os dados estão em uso por outra operação. Tente novamente em instantes." }`; as demais respondem 503 pelo tratamento comum de exceções, que passou a reconhecer esse tipo (antes, 500, inclusive com o Firestore não configurado). O cliente pode repetir com a mesma `Idempotency-Key`. Reset e restauração podem ter etapas anteriores confirmadas; repetir o mesmo pedido retoma do cursor. A captura do contrato não mudou: rotas, políticas e esquemas são os mesmos, e o 503 já existia nessas rotas.

No emulador, cada pedido tem 2 segundos para obter todas as travas. A disputa foi reproduzida com gravações que seguram um lançamento cada enquanto esperam um documento preso por outra transação: a leitura do livro espera um lançamento após o outro e estoura o prazo. Sem a repetição, o teste falha. Outro teste aborta uma leitura em transações alternadas de reset, restauração, conversão, expurgo e rotinas (na primeira leitura, cada etapa é abortada uma vez e repetida), e confere que o resultado é o de uma única execução. Os dois ficam na suíte Identity.

**Revogação (29/12/2026).** `statements/import` e `statements/migrations/{id}/revert` passaram de `token` para `current` na matriz: reconsultam a conta a cada chamada, como exportação, reset e restauração. As duas retiram ou repõem lançamentos em lote (`?mode=migrate` troca os lançamentos por cotas e guarda a cópia; a reversão restaura a cópia). `/import` só inclui lançamentos e continua `token`; a prévia não grava e também continua. O critério está na [E02](seguranca.md#quando-a-rota-da-carteira-é-current). O custo é uma consulta de conta por gravação de extrato, com limite de 5 segundos, sem leitura adicional no Firestore. Para reverter a política, voltar as duas linhas de `access.csv` para `token`, junto com os testes e a E02; não há efeito em dados.

**Rules (29/12/2026).** `rules.test.cjs` cobre `planQuotes` e `planMigrations` nos dois bancos. O cliente não lê nem grava, nem o próprio titular: o acesso é só pela API. As regras não mudaram; a negação padrão já cobria as duas coleções. Suítes executadas neste ambiente pela primeira vez: Rules 8 de 8, Authority 18 testes e o ensaio de corte e reversão. Liberar cada operação ao titular, em cada coleção e banco, faz a suíte falhar.

#### Rotas e formato sem nome de emissor

As rotas, os esquemas e a conciliação não citam o IFM. O que é próprio de um emissor é só a leitura do arquivo.

| Parte | Onde | Depende do emissor |
|---|---|---|
| Formato do extrato | `PlanStatement` (plano, competências, perfil, cota e movimento, rendimento e saldo por origem) | Não |
| Cadastro do emissor | `PlanSource(Key, AssetClass, Tickers)`: chave, classe e ticker de cada perfil. A chave prefixa os identificadores externos (`{chave}:{plano}:{competência}:...`) | Dados, não código |
| Leitor | `IStatementSource.Parse`. Hoje só `IfmStatementSource` | Sim |
| Escolha do leitor | `StatementSources.Read`: o primeiro leitor que reconhece um plano no arquivo, ou o indicado em `?source=` | Não |
| Conciliação, prévia, gravação, cotas | `PlanStatementImport`, `PreviewStatementHandler`, `ImportStatementUseCase`, `IPlanLedger` | Não |
| Rotas | `POST /api/v1/portfolio/statements/preview` e `/statements/import` | Não |

Um emissor novo é uma classe de leitura e uma linha de registro em `ServiceCollectionExtensions`. Contrato, matriz de acesso, Firestore e aplicativo não mudam. A prévia devolve `source` e `planId`; `source` desconhecido em `?source=` responde 400 `unknown_source`. A tentativa de gravação assina a fonte indicada e o hash do arquivo.

Limites conhecidos:

- A trava `legacy_rows` reconhece os tickers do cadastro do emissor. Os tickers ainda vivem no código do leitor, não em um cadastro do titular; dois planos do mesmo emissor com perfis de mesmo nome dividiriam os tickers.
- O formato supõe duas origens (participante e patrocinadora). Um PGBL ou VGBL individual teria só uma, e portabilidade e resgate ainda não têm tipo próprio.
- Cotas e aportes em unidades só entram pelo extrato. Não há entrada manual pelas rotas comuns.

Não feito na etapa 2:

- Cópia dos lançamentos removidos para reversão, modo `migrate`, aporte pendente e recusa de lançamentos em reais em ticker com cotas (etapa 3).
- Teste HTTP da rota de gravação com conta alheia, escopo errado e credencial expirada. Feito depois da etapa 4 (ver "Autorização das rotas de extrato").
- OpenSpec do Flutter: rota e esquema `StatementImportResult` não revistos lá.

#### Onde as cotas ficam

Coleção `users/{uid}/planQuotes`, um documento por ticker:

```
{ ownerId, ticker, quotes: { "2026-11-30": "50.5320", ... }, updatedAt }
```

- A cota é gravada como texto decimal, para manter as 4 casas do extrato.
- A coleção entra na lista `Collections` de `FirestorePortfolioRepository`. Com isso ela passa a fazer parte da leitura auditada do livro (`ReadBookAsync`), do token de leitura, da verificação de titular e de qualquer gravação com revisão. Uma cota alterada por fora invalida a revisão, como já acontece com um lançamento.
- `PortfolioSnapshot` ganha `PlanQuotes` (opcional, vazio por padrão). O contrato de leitura não muda, porque `PortfolioReadResponse` lista os campos que publica.
- A coleção entra também em `ResetGroups`, para o reset e a restauração cobrirem as cotas. A validação de cópias exige hoje exatamente os grupos atuais (`counts.Count == ResetGroups.Length`); ela precisa aceitar cópias anteriores sem o grupo novo, ou as cópias existentes deixam de restaurar.
- Regras do Firestore: sem acesso do cliente (a regra padrão já nega). O acesso é só pela API. Incluir o caminho em `rules.test.cjs`.

Custo por leitura completa do livro: uma consulta paginada a mais e um documento por perfil com lançamentos (4 no máximo hoje). Um plano com 30 anos de cotas ocupa cerca de 9 KB por documento. Sem índice novo.

#### Como as cotas chegam ao cálculo

Um único ajudante em `ConsolidationContextHelper` aplica `PlanQuoteBook.Accept(lançamentos, snapshot.PlanQuotes)` e devolve o contexto com `PlanQuotes`. Ele precisa ser chamado em todos os pontos que recalculam ou leem com contexto:

| Ponto | Arquivo |
|---|---|
| Adicionar, excluir, importar lote, importar carteira, reconciliar, alterar avaliação | `AddTransactionUseCase`, `DeleteTransactionUseCase`, `ImportBatchUseCase`, `ImportPortfolioUseCase`, `ReconcilePortfolioUseCase`, `UpdateAssetValuationUseCase` |
| Leitura sem projeção atual | `PortfolioUseCases` (`GetPortfolioUseCase`) |
| Extrato e consultas | `LedgerReader` |
| Rotinas | `OfficialMarketCollector`, `WealthHistoryBackfill` |

Esquecer um ponto é o maior risco do desenho: esse ponto republicaria a previdência pela regra antiga sobre um livro em cotas. Cada ponto ganha um teste que recalcula um livro em cotas e compara o saldo com cotas × cota.

#### Uma operação para gravar o extrato

A gravação mensal e a migração são a mesma operação: remover um conjunto de lançamentos, criar outro e gravar as cotas, em uma revisão. Na gravação mensal o conjunto removido é vazio ou é só o aporte pendente da competência que acabou de ser publicada.

Porta nova na camada de aplicação:

```csharp
public sealed record PlanLedgerChange(
    IReadOnlyList<string> Removals, IReadOnlyList<PortfolioTransaction> Additions,
    IReadOnlyList<PlanQuote> Quotes, string? Archive);

public interface IPlanLedger
{
    Task ReplaceAsync(PortfolioSnapshot basis, PlanLedgerChange change, IReadOnlyList<PortfolioAsset> assets,
        PortfolioConsolidatedSummary summary, OperationReceipt receipt, CancellationToken ct);
}
```

O adaptador usa o mesmo `PublishAsync` de `CommitAsync`: confere o recibo, relê o livro inteiro na transação, compara revisão e token, grava e cria o recibo. A ação do recibo é `plan_statement` e o identificador é `ifm:{cnpb}:{competência final}`.

O que falta no adaptador:

- **Troca no livro diário.** `DailyLedger.Insert` reempacota o dia a partir da leitura, e `DailyLedger.Delete` remove um lançamento por vez. Usar os dois no mesmo dia regravaria o lançamento removido. É preciso um `DailyLedger.Replace` que monte, para cada dia afetado, o conjunto final (existentes, menos removidos, mais novos) e grave cada documento uma vez.
- **Índice de dias.** `SetRevision` recebe hoje as inclusões e um único `deleteId` para atualizar `ledgerDaysV1`. Precisa aceitar a lista de remoções ou regerar o índice.
- **Recibo.** A validação de `CommitAsync` só conhece `add`, `delete`, `valuation`, `reconcile` e `import`. A ação nova confere: nenhuma remoção fora do livro, todo lançamento novo do titular, toda cota com ticker presente nos lançamentos novos ou já existentes.

Tamanho da migração real, em uma transação: até 76 documentos de dia alterados ou removidos, cerca de 79 criados, cerca de 100 posições regravadas (comportamento atual de toda gravação), resumo, retornos, revisão, recibo, 3 documentos de cotas e a cópia dos removidos. São cerca de 265 gravações. Confirmar no emulador com um livro do tamanho do real antes de executar.

#### Caso de uso

`ImportStatementUseCase`, no molde de `ReconcilePortfolioUseCase`:

1. `PortfolioWrite.ReadBasisAsync` com a tentativa (`X-Expected-Revision` e chave de idempotência). A assinatura cobre o hash do PDF e o modo.
2. Lê o PDF, monta a prévia e recusa se não for gravável.
3. Modo `append` (padrão): recusa se existir lançamento antigo. Modo `migrate`: aplica as travas da seção 9.3 e monta o conjunto removido.
4. Recalcula posições e resumo com as cotas novas no contexto e chama `IPlanLedger.ReplaceAsync`.
5. Perda de resposta: a repetição com a mesma chave devolve o recibo. A mesma chave com outro PDF falha.

Rota `POST /api/v1/portfolio/statements/import`, `portfolio:write`, sujeita a `Portfolio:PauseImports` e `Portfolio:FreezeForMigration`. A simulação da migração é a própria prévia com `?mode=migrate`, que passa a devolver o antes e o depois sem gravar.

#### Reversão

A cópia dos lançamentos removidos fica em `users/{uid}/planMigrations/{operationId}`, fora do livro auditado, gravada na mesma transação. A operação inversa remove os lançamentos `ifm:` e as cotas e recria os originais, também como `IPlanLedger.ReplaceAsync`. Em aberto: por quanto tempo guardar a cópia (os recibos expiram em 7 dias) e se o mecanismo de cópia do reset (`portfolioBackups`) serve no lugar de uma coleção nova.

#### Proteções que entram junto

- Recusa de lançamento em reais em ticker com cotas, em `AddTransactionUseCase` e nas importações. Sem isso, reimportar o arquivo do Investidor 10 recria os lançamentos antigos e `PlanQuoteBook.Accept` volta o ticker inteiro para a regra antiga.
- Exclusão de um aporte em cotas continua permitida; a prévia seguinte o mostra como novo.
- `ExportPortfolioUseCase` e `ImportPortfolioUseCase` precisam levar as cotas, ou uma carteira exportada e reimportada perde a avaliação por cota.

#### Testes exigidos

| Teste | Tipo |
|---|---|
| `DailyLedger.Replace`: remoção e inclusão no mesmo dia, dia que esvazia, dia que passa de 16 lançamentos | unidade |
| Troca atômica, conflito de revisão, repetição com a mesma chave, chave com outra carga | emulador |
| Conta alheia, escopo errado, credencial expirada na rota de gravação | emulador |
| Reset e restauração com cotas; cópia antiga sem o grupo novo | emulador |
| Regras: cliente não lê nem grava `planQuotes` e `planMigrations` | regras |
| Cada ponto de recálculo com livro em cotas | unidade |
| Migração de um livro sintético do tamanho do real, com outros ativos inalterados | emulador |

#### Ordem sugerida

1. Armazenamento e leitura das cotas, com os pontos de recálculo. Sem rota de gravação, nenhuma cota existe e nada muda em produção. **Feito**, salvo as suítes Rules e Authority.
2. `DailyLedger.Replace`, a porta e a gravação mensal (`append`). **Feito.**
3. Modo `migrate`, a cópia para reversão e as proteções. **Feito**, com as diferenças listadas no estado da etapa 3.
4. Exportação, importação e reset. **Feito**, com as decisões listadas no estado da etapa 4.

## 5. Contratos

Os contratos `openapi.yaml` e `firestore-contract.json` ficam em `openspec/contracts/` do app. A especificação e as mudanças da API ficam em `openspec/` deste repositório. Antes do código, abrir uma mudança em `openspec/changes/` com:

| Contrato | Mudança |
|---|---|
| `firestore-contract.json` | Coleção de cotas do titular; `contributionOrigin` em transações; `planId`, `planProfile`, `joinedAt`, `taxOptionStatus` em produtos customizados |
| `openapi.yaml` | Prévia e gravação da importação de extrato; novos valores `plan_quote`, `missing_quote`, `statement_stale`, `manual_superseded`; novos indicadores |
| Spec de ativos | Cenários Given/When/Then para aporte no fechamento, troca de perfil e extrato atrasado |

## 6. Fases

| Fase | Entrega | Depende de |
|---|---|---|
| 1 | Domínio: avaliação `plan_quote`, retorno mensal e regra de fim de dia, com cotas injetadas pelo contexto. Testes com a série da seção 2.4 | — |
| 2 | Armazenamento das cotas e marcas, `IfmStatementParser`, conciliação, conversão de perfil, importação com prévia | Fase 1, contrato Firestore, dependência de PDF |
| 3 | Origem da contribuição, cadastro do plano, indicadores e regra de frescor | Fase 2 |
| 4 | Cenários de imposto e incentivo fiscal | Fase 3, regulamento |
| 5 | Telas no app Flutter | Contratos da seção 5 |

A fase 1 não muda esquema nem contrato e já pode ser validada contra o portal.

## 7. Testes

- **Avaliação.** Cotas × cota; sem cota; cota atrasada; manual posterior ignorado.
- **TWR.** Aporte no dia da cota não altera o retorno do mês; primeiro aporte com fator 1; caminho Agressivo → Conservador fecha em 11,26% em 2026.
- **Conversão.** Par único por dia; valor transferido igual nas duas pernas; mês da troca rende pelo perfil antigo.
- **Importação.** Reimportar não duplica; divergência de centavo ou de cota bloqueia a competência; movimento desconhecido bloqueia.
- **Legado.** Ativo de previdência sem cotas mantém exatamente o resultado atual.

## 8. Pendências

1. **Regulamento do plano.** Regras de resgate do saldo da patrocinadora, carência e portabilidade não foram lidas. O próprio extrato avisa que o direito ao saldo depende das condições de exigibilidade do regulamento.
2. **Modo do manifesto privado em produção.** Ver seção 9.3, verificação 1: com digest único a migração desliga a referência privada de toda a carteira.
3. **Movimentos fora do padrão.** Resgate, portabilidade, contribuição esporádica e aporte avulso não têm exemplo. O parser os rejeita até haver um.
4. **Cota com mais casas.** O PDF traz 4 casas; a tela do portal traz 8. As 4 casas bastam para as tolerâncias acima. Se a diferença de centavos incomodar, a alternativa é digitar a cota da tela na importação mensal.

Resolvidas com os PDFs: formato do arquivo, movimentos anteriores a 11/2025, trocas de perfil antigas (uma, em 12/2023) e a data de fechamento da cota.

## 9. Cadastro atual e migração

Verificado em 2026-12-28 por leitura direta do livro do titular (somente leitura).

### 9.1 Como está hoje

| Item | Estado |
|---|---|
| Ativo | Um único ticker, `PREV-IFM-B3`, sem perfil |
| Lançamentos | 76, de 09/2020 a 12/2026, todos `Compra` / `Negociação` |
| Quantidade e preço | Quantidade 1 e preço igual ao valor do aporte; nenhuma cota |
| Origem | Participante e patrocinadora somados em um lançamento por mês |
| Identificador | `inv10:` (importados do Investidor 10) |
| Avaliação | Curva `prefixado` 10,95% a.a. no ativo; sem saldo manual, sem `Pricing` gravado |
| Produto customizado | Nenhum |

### 9.2 O que confere e o que não confere

- **Contribuições conferem.** A soma por ano dos lançamentos é igual à soma oficial (cotas compradas × cota de cada competência) de 2020 a 2026, com diferença total de R$ 0,02 por arredondamento. Não falta nem sobra aporte.
- **Datas divergem em alguns meses.** Há lançamentos fora do último dia da competência (por exemplo, uma competência lançada no meio do mês seguinte e outra no dia 1). O valor está certo; o mês de caixa não.
- **Uma contribuição de dezembro ainda não existe no portal.** Não dá para conferi-la até a competência ser publicada. Ela cai na regra `pending_quote` de D2.
- **Saldo é estimativa.** Vem da curva prefixada, não da cota. Ficou cerca de 0,9% abaixo do saldo oficial de novembro somado à contribuição de dezembro, antes de qualquer rendimento de dezembro.
- **Rentabilidade exibida não é TWR.** Os cerca de 91% rotulados `twr_daily` são a própria curva de 10,95% a.a. composta desde 2020. A variação da cota no mesmo período é de 76,7% até novembro (27,8150 → 47,1504 no caminho B3/Agressivo, depois 48,4770 → 50,5320 no Conservador).

### 9.3 Plano de migração

Nada disto foi executado. A migração é uma operação única e atômica: ou troca tudo, ou não muda nada.

#### O que muda no livro

| Antes | Depois |
|---|---|
| 76 lançamentos `Compra` em reais em `PREV-IFM-B3`, um por mês, participante e patrocinadora somados | 150 aportes em cotas (um por origem e competência, de 09/2020 a 11/2026) em `PREV-IFM-B3`, `PREV-IFM-B3-AGR` e `PREV-IFM-B3-CONS` |
| Nenhuma troca de perfil | 2 pares de `Conversão` (competências 12/2023 e 07/2026) |
| Curva prefixada 10,95% a.a. | 77 cotas gravadas na mesma revisão dos lançamentos; avaliação `plan_quote` |
| Lançamento de 15/12/2026, ainda sem competência no portal | Decisão A abaixo |

Os 75 lançamentos antigos até 11/2026 somam o mesmo que os 150 aportes do extrato (diferença de R$ 0,02). As datas passam para o último dia de cada competência.

#### Efeito esperado nos números

| Número | Hoje | Depois |
|---|---|---|
| Saldo | Curva, cerca de 0,9% abaixo do oficial | Cotas × cota de novembro (a R$ 0,02 do oficial), mais a contribuição de dezembro pelo valor de face, se mantida |
| Custo | Soma dos aportes | Igual: a conversão carrega o custo para o perfil novo |
| Rentabilidade do ativo | Cerca de 91% (a curva composta, rotulada como TWR) | Por perfil: o ativo `-CONS` mostra só a variação da cota desde 07/2026 (cerca de 4%) |
| TWR da previdência no período | Cerca de 91% | 76,70% desde 09/2020; 11,26% em 2026 |
| Histórico mensal de patrimônio | Curva | Recalculado pela cota em todos os meses desde 2020 |

A queda da rentabilidade exibida no ativo é a consequência mais visível. O retorno do plano inteiro passa a aparecer só na classe e na carteira até a fase 3 trazer `returnSinceInception`.

#### Decisões que são suas

- **A. Contribuição de dezembro.** O lançamento de 15/12/2026 não está no extrato. Opção recomendada: mantê-lo como aporte sem cota, pelo valor de face, com identificador `ifm:{cnpb}:2026-12:pendente`, e trocá-lo pelos aportes oficiais quando a competência sair. A alternativa é removê-lo e aceitar o patrimônio menor até a publicação.
- **B. Rentabilidade por perfil.** Aceitar a exibição por perfil descrita acima, ou adiar a migração até a fase 3.
- **C. Onde executar.** Pela API publicada, com o seu login (exige publicar as fases 1 e 2 antes), ou por execução local contra a base de produção com sua autorização explícita.

#### Verificações antes de escrever código (somente leitura)

1. **Modo do manifesto privado em produção.** Com digest único, `TwrPrivateRelease.Apply` rejeita o manifesto inteiro se qualquer lançamento até a data final do manifesto não tiver identificador `inv10:`. Os aportes `ifm:` começam em 2020, então a migração desligaria a referência de pagamentos e os saldos de RDB de toda a carteira. Nesse modo o manifesto precisa ser regerado junto, ou a migração espera a troca para digest por instrumento. Com digest por instrumento não há efeito.
2. **Formato de armazenamento dos 76 lançamentos.** A exclusão existente remove um documento por operação. Confirmar se cada lançamento é um documento antes de desenhar a troca atômica.
3. **Limite de escrita.** A troca remove 76 e cria cerca de 155 documentos, mais ativos e resumo. Confirmar que cabe em uma transação do Firestore.
4. **Metas e alertas** ligados a `PREV-IFM-B3`, e o nome de exibição dos novos ativos.

#### Código que falta

O desenho está na seção 4.9: armazenamento das cotas, operação de troca no repositório, caso de uso com simulação, regra do aporte pendente, recusa de lançamentos em reais em ticker de plano e cópia dos lançamentos removidos.

#### Travas da operação

A troca só grava se todas valerem:

- o extrato concilia sem nenhuma pendência;
- todos os lançamentos a remover são de `PREV-IFM-B3` e têm identificador `inv10:`;
- a soma por ano dos lançamentos removidos é igual à soma dos aportes criados (tolerância de R$ 0,05 por ano);
- só sobra fora do extrato o que for posterior à última competência publicada;
- a revisão da carteira é a mesma da simulação;
- o saldo de todos os outros ativos é idêntico antes e depois.

#### Sequência

1. Exportar a carteira (`/export`) como cópia independente.
2. Simular e conferir a tabela de antes e depois.
3. Executar com a revisão da simulação.
4. Conferir: saldo igual ao oficial de novembro (R$ 0,10) mais o pendente; TWR de 2026 em 11,26%; soma das contribuições por ano inalterada; outros ativos inalterados; referência de pagamentos e saldos de RDB ainda aceitos.
5. Se alguma conferência falhar, reverter: a operação inversa remove os lançamentos `ifm:` e recria os 76 a partir do documento de migração. As cotas gravadas ficam inertes sem lançamentos em cotas.

### 9.4 Riscos da migração

- **Manifesto privado.** Descrito na verificação 1. É o único risco que afeta outros ativos.
- **Histórico de patrimônio.** O saldo mensal passado muda de curva para cota. A série de patrimônio e os retornos mensais já publicados serão recalculados; a revisão de retornos deve registrar o motivo.
- **Ticker reaproveitado.** `PREV-IFM-B3` muda de significado (de "tudo" para "perfil único até 12/2023") e fica zerado depois da conversão.
- **Série mensal por instrumento.** Lacunas no primeiro mês de cada perfil e nos meses de conversão (seção 4.8).
- **Relatório de imposto.** As conversões carregam o custo, então não devem gerar ganho. Conferir os anos de 2023 e 2026 na simulação.
- **Reset e backup da carteira** precisam incluir as cotas, conforme o armazenamento que for desenhado (seção 4.8).

### 9.5 Resultado das verificações (2026-12-28, somente leitura)

| Verificação | Resultado |
|---|---|
| Modo do manifesto privado | Digest por instrumento (99 instrumentos, período até 2026-12-20). `PREV-IFM-B3` tem digest próprio e não aparece em saldos, pagamentos, marcas nem conversões. A migração não afeta a referência privada dos outros ativos |
| Armazenamento dos lançamentos | Documentos diários com um mapa `rows` (até 16 lançamentos por documento). Os 76 lançamentos da previdência estão em 76 documentos, 29 deles divididos com outros ativos |
| Limite de escrita | Não conferido: depende do caminho de gravação da `main` (abaixo). A ordem de grandeza é de 150 documentos alterados ou criados |
| Metas e alertas | Nenhum alerta, nenhuma meta no ativo e nenhuma meta por classe. O nome de exibição do ativo é o próprio ticker |

**Base de código.** As fases 1 e 2 foram escritas primeiro sobre a branch `codex/gerencial-24` (24/12), 119 commits atrás da `main`, e depois portadas para a `main` (seção 4.8). O formato de documentos diários (`DailyLedger`) e os comandos versionados só existem na `main`; a operação de troca da seção 9.3 precisa ser desenhada contra o repositório de lá, junto com o armazenamento das cotas.

## 10. Um plano, um ativo (30/12/2026)

Substitui D2 e D3 para o IFM. A primeira migração em produção gravou um ativo por perfil, e o plano apareceu dividido: a lista de ativos mostrava só o perfil atual, com as movimentações e a rentabilidade desde a última troca. Os dados estavam certos e a apresentação não servia.

**Decisão.** Todos os perfis do IFM usam o ticker `PREV-IFM-B3`. O perfil é a forma como o plano está aplicado, não outra posição.

**Troca de perfil.** O dinheiro não muda e a quantidade de cotas muda. O extrato gera:

- as contribuições da competência da troca no dia do fechamento, pela cota do perfil antigo, que é a cota do ticker nesse dia;
- uma linha `Grupamento` ou `Desdobramento` no dia 1 do mês seguinte, com a diferença de cotas, total zero e identificador `ifm:{cnpb}:{aaaa-mm}:troca`. Depois dela a quantidade é a que o extrato mostra;
- a cota do perfil antigo no dia do fechamento e a do novo no dia 1 seguinte.

A quantidade da contribuição do mês da troca fica na unidade do perfil antigo. O valor em reais é o do extrato.

**Retorno.** O retorno diário e o mensal são calculados pelo saldo e atravessam a troca sem ajuste. A rentabilidade do ativo é a razão entre as cotas multiplicada pela razão das quantidades em cada troca (`PlanQuotes.UnitScale`). Um ativo avaliado por cota do plano não recebe a lacuna `split_basis`: cota e quantidade vêm juntas do extrato.

**Livro gravado no formato antigo.** A prévia traz `stale_rows` e não grava enquanto existir lançamento do plano que o extrato não escreveria de novo. O caminho é desfazer a migração (`/statements/migrations/{id}/revert`) e migrar outra vez. As cotas gravadas para os tickers por perfil ficam sem uso e não avaliam nada.

**Outras fontes.** Uma fonte que mapeie perfis para tickers diferentes continua gerando o par de `Conversão`.

**Limites.** A linha da troca aparece na lista com o tipo de evento corporativo e a nota "Troca de perfil". O app não foi alterado nem testado com esse livro.
