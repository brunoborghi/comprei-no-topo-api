# Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: BRAPI como primeira fonte de mercado da B3
A API SHALL consultar a BRAPI antes de qualquer outra fonte para cotação, velas, proventos novos e eventos de quantidade de ativos da B3, e SHALL informar em `Source` a fonte que de fato serviu cada resposta. A ordem SHALL voltar à anterior por configuração, sem mudança de código.

#### Scenario: Cotação em lote
- **GIVEN** um pedido de cotação com 45 tickers da B3
- **WHEN** a API consulta a BRAPI
- **THEN** são feitas 3 requisições de até 20 tickers
- **AND** cada cotação devolvida tem `Source` igual a `brapi`

#### Scenario: Ticker que a BRAPI não devolve
- **GIVEN** um lote em que a BRAPI omite um ticker
- **WHEN** a resposta é montada
- **THEN** só esse ticker é pedido à fonte seguinte
- **AND** a cotação dele informa a fonte que respondeu

#### Scenario: BRAPI em pausa
- **GIVEN** a BRAPI em pausa depois de um `429`
- **WHEN** chega um pedido de cotação ou de velas
- **THEN** a resposta vem da fonte seguinte ou do último valor guardado, com a data original
- **AND** nenhum valor vira zero

#### Scenario: Velas no intervalo pedido
- **GIVEN** um ativo da B3 e um intervalo intradiário que a BRAPI não guarda para o período, como um mês em velas de 1 hora
- **WHEN** o app pede as velas
- **THEN** a fonte seguinte é consultada com o mesmo período e o mesmo intervalo
- **AND** a resposta traz o `range` e o `interval` pedidos e informa em `clock.source` a fonte que respondeu

#### Scenario: Nenhuma fonte tem o intervalo pedido
- **GIVEN** um intervalo intradiário que a BRAPI não guarda e a fonte seguinte indisponível
- **WHEN** o app pede as velas
- **THEN** a série vem diária, com `interval` igual a `1d` e `isIntraday` falso

#### Scenario: Ordem anterior por configuração
- **GIVEN** `MARKET_B3_PRIMARY` com o valor `yahoo`
- **WHEN** chega um pedido de cotação da B3
- **THEN** o Yahoo é consultado antes da BRAPI

### Requirement: Uso da cota da BRAPI
A API SHALL contar toda requisição enviada com a chave, SHALL respeitar um teto diário e um limite de chamadas simultâneas, e SHALL reduzir o uso por classe quando a cota do mês estiver perto do fim. Sem a contagem disponível, nenhuma requisição com a chave SHALL ser enviada.

#### Scenario: Teto diário atingido
- **GIVEN** o teto diário de requisições atingido
- **WHEN** chega um pedido que precisaria da BRAPI
- **THEN** a API responde com a fonte seguinte ou com o valor guardado
- **AND** nenhuma requisição com a chave é enviada

#### Scenario: Cota do mês abaixo de 10%
- **GIVEN** a cota restante do mês abaixo de 10% do limite
- **WHEN** chega um pedido de detalhe de fundo, demonstração, opção ou notícia
- **THEN** a BRAPI não é chamada para esse pedido
- **AND** cotação e proventos continuam sendo atendidos pela BRAPI

#### Scenario: Rota sem cota
- **GIVEN** uma leitura do catálogo de tickers ou do calendário de pregão
- **WHEN** a requisição é enviada
- **THEN** o contador de uso não muda

### Requirement: Provento da BRAPI pelo valor pago na época
A API SHALL usar o valor nominal por cota informado pela BRAPI (`rawRate`) como valor do provento, sem reconstituí-lo a partir do valor ajustado, e SHALL manter o identificador público que o evento já tinha.

#### Scenario: Provento anterior a uma bonificação
- **GIVEN** um provento pago antes de uma bonificação do mesmo ativo
- **WHEN** o evento é lido da BRAPI
- **THEN** o valor por cota é o pago na época
- **AND** o identificador do evento é o mesmo que ele tinha antes desta mudança

#### Scenario: Data de pagamento que é prazo
- **GIVEN** um provento em que a BRAPI informa que a data de pagamento é um prazo
- **WHEN** o evento é emitido
- **THEN** a data de pagamento vem marcada como estimada

#### Scenario: Amortização de fundo
- **GIVEN** uma amortização publicada para um FII
- **WHEN** a renda e o DY do ativo são calculados
- **THEN** a amortização não entra em nenhum dos dois

### Requirement: Eventos de quantidade a partir da BRAPI
A API SHALL emitir desdobramento, grupamento e bonificação a partir dos eventos de quantidade da BRAPI, com numerador e denominador, e SHALL usar o Yahoo só quando a BRAPI não os tiver.

#### Scenario: Bonificação
- **GIVEN** uma bonificação de 10% publicada pela BRAPI
- **WHEN** os eventos do ativo são lidos
- **THEN** existe um evento `bonus` com a proporção de 11 para 10
- **AND** os proventos anteriores não são divididos por ela

### Requirement: Divergência entre o histórico conciliado e a BRAPI
Quando o evento guardado em uma janela conciliada difere do evento da BRAPI, a API SHALL manter o evento guardado e SHALL registrar a divergência para decisão do titular.

#### Scenario: Valor diferente em janela conciliada
- **GIVEN** um provento conciliado e o mesmo provento na BRAPI com valor 3% maior
- **WHEN** os eventos são sincronizados
- **THEN** o livro continua com o valor conciliado
- **AND** o diagnóstico por fonte do ticker lista a divergência
- **AND** a leitura da carteira traz a pendência `source_divergence` para o ativo

### Requirement: Fechamento diário de ações guardado
A API SHALL guardar o fechamento diário bruto e o ajustado dos ativos da B3 em carteira e SHALL usá-los no retorno diário antes de consultar a rede.

#### Scenario: Dia anterior a um desdobramento
- **GIVEN** um ativo com desdobramento e fechamentos guardados
- **WHEN** o retorno diário de um dia anterior ao evento é calculado
- **THEN** o saldo usa o fechamento bruto daquele dia com a quantidade daquele dia

### Requirement: Imposto dos Fundos Listados
A apuração de imposto SHALL decidir a regra de um ativo da classe `Fundos Listados` pelo tipo do fundo no catálogo guardado. FI-Infra SHALL ser isento na venda. Fiagro SHALL seguir a regra dos FIIs, no mesmo grupo. FIP, FIDC e fundo fora do catálogo SHALL ficar fora do cálculo, marcados como a conferir, e SHALL NOT receber imposto estimado.

#### Scenario: Venda de FI-Infra com lucro
- **WHEN** o titular vende com lucro cotas de um fundo cujo tipo no catálogo é `fi-infra`
- **THEN** o ganho aparece como isento
- **AND** nenhum imposto é estimado para essa venda

#### Scenario: Venda de Fiagro
- **WHEN** o titular vende cotas de um fundo cujo tipo no catálogo é `fi-agro`
- **THEN** o resultado entra no grupo dos FIIs, a 20%
- **AND** compensa com prejuízo e ganho de FIIs

#### Scenario: Venda de FIP ou FIDC
- **WHEN** o titular vende cotas de um fundo cujo tipo no catálogo é `fip` ou `fidc`
- **THEN** a venda aparece marcada como a conferir
- **AND** o imposto do mês não inclui valor estimado para ela

#### Scenario: As demais classes não mudam
- **WHEN** a apuração roda sobre uma carteira sem Fundos Listados
- **THEN** o resultado é igual ao de antes desta mudança

## MODIFIED Requirements

### Requirement: Identidade canônica de provento multi-fonte
A API `.NET 10` MUST consolidar dividendos, JCP e rendimentos de FIIs provenientes de BRAPI, B3, Yahoo e CVM em um único fato econômico por `ticker`, tipo, competência mensal e valor por cota. Eventos do mesmo pagamento MUST NOT permanecer duplicados só porque a `exDate` ou a fonte diferem em um dia ou um mês. Em duplicata, a ordem de precedência MUST ser BRAPI, B3, Yahoo, CVM, exceto quando a data da BRAPI for aproximada.

#### Scenario: FII com rendimento mensal publicado por B3 e CVM
- **GIVEN** `HGRU11` com rendimento de competência `2026-06` presente na B3 com `exDate` de fim de mês e na CVM com `exDate` de referência deslocada
- **WHEN** a API sincroniza ou consulta os eventos corporativos do ticker
- **THEN** o cache `market_corporate_events/HGRU11` contém um único evento daquela competência, com a fonte oficial B3 prevalecendo sobre a CVM

#### Scenario: Duas fontes com a mesma exDate e valores arredondados diferentes
- **GIVEN** o mesmo dividendo de `PETR4` retornado pela BRAPI e pela B3 com `amountPerShare` diferindo apenas no arredondamento
- **WHEN** o merge de eventos é persistido
- **THEN** um único evento é mantido e o valor por cota da BRAPI é o utilizado no cálculo

#### Scenario: Rendimento de FII com data aproximada na BRAPI
- **GIVEN** um rendimento de FII em que a BRAPI informa que a data veio do relatório mensal, e o mesmo rendimento na B3 com `exDate` e `paymentDate`
- **WHEN** o merge de eventos é persistido
- **THEN** um único evento é mantido, com as datas da B3

### Requirement: Sync oficial só substitui conciliação quando a B3 traz paymentDate
Quando há uma escolha administrativa histórica, `POST /api/v1/admin/market/sync-official` MUST substituir a janela daquele ticker somente se a B3 devolver proventos com `paymentDate`. Se a B3 falhar, voltar vazia ou sem `paymentDate`, o cache conciliado MUST permanecer, e nenhuma outra fonte, inclusive a BRAPI como primeira fonte, MUST regravar essa janela.

#### Scenario: Sync preserva a escolha do admin quando a B3 falha
- **GIVEN** o cache de `PETR4` gravado pelo admin a partir de uma fonte com `paymentDate`
- **WHEN** o sync oficial executa e a B3 não devolve proventos com `paymentDate`
- **THEN** o documento compartilhado de `PETR4` permanece o da conciliação administrativa

#### Scenario: Sync substitui a janela quando a B3 oficial responde
- **GIVEN** o cache de `PETR4` gravado pelo admin
- **WHEN** o sync oficial obtém da B3 proventos com `paymentDate`
- **THEN** a janela até o presente é atualizada com a série oficial, preservando o histórico anterior

#### Scenario: BRAPI não regrava a janela conciliada
- **GIVEN** o cache de `PETR4` gravado pelo admin
- **WHEN** a BRAPI devolve proventos com `paymentDate` para a mesma janela
- **THEN** o documento compartilhado de `PETR4` permanece o da conciliação administrativa
- **AND** as diferenças ficam registradas como divergência

### Requirement: Coleta oficial e gratuita de proventos B3 (Ações e FIIs) com cache em `market_corporate_events`
A API `.NET 10` MUST consultar os endpoints públicos oficiais da B3 para dividendos, JCP e rendimentos de FIIs como fonte de conferência e reserva dos eventos corporativos de ativos B3, depois da BRAPI (mesclando com BRAPI/Yahoo/Dumps sem duplicar), persistindo os eventos consolidados em `market_corporate_events/{ticker}` no Firestore compartilhado.

#### Scenario: FII B3 (`HGRU11`) com rendimentos mensais omitidos pelo Yahoo
- **GIVEN** o ticker `HGRU11` (`FIIs`) cujos proventos mensais não constam no Yahoo Finance e a BRAPI indisponível
- **WHEN** a API sincroniza ou consulta eventos corporativos para `HGRU11`
- **THEN** os rendimentos mensais oficiais da B3 (com `exDate`, `paymentDate` e `amountPerShare`) são retornados, persistidos em `market_corporate_events/HGRU11` e contabilizados no `totalDividendsBrl` e `profitabilityPct` (TWR)

#### Scenario: BRAPI disponível
- **GIVEN** o ticker `HGRU11` com rendimentos na BRAPI e na B3
- **WHEN** a API sincroniza os eventos corporativos
- **THEN** os rendimentos persistidos têm a BRAPI como fonte, e a B3 é usada para conferir valor e datas

### Requirement: Recusa da B3 com a BRAPI respondida
A coleta oficial SHALL deixar proventos em `pending` só quando nenhuma fonte respondeu sobre o ativo. A recusa da B3 SHALL aparecer em `partitions` com a fonte e o motivo, sem identificar o ativo.

#### Scenario: BRAPI respondeu e a B3 foi recusada
- **GIVEN** um ativo da B3 com os proventos do dia respondidos pela BRAPI
- **WHEN** a resposta da B3 falha, vem sem data de pagamento em histórico escolhido pelo administrador ou passa do limite do histórico
- **THEN** o histórico salvo permanece e `pending` não traz `dividends`
- **AND** `partitions` traz `b3.dividends` com o motivo

#### Scenario: Nenhuma fonte respondeu
- **GIVEN** a BRAPI sem resposta no dia
- **WHEN** a resposta da B3 é recusada
- **THEN** `pending` traz `dividends` e `partitions` traz o motivo
