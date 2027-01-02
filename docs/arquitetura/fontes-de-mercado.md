# Fontes de mercado

Para quem precisa saber de onde vem cada dado de mercado. Ao fim, você sabe que fonte responde por cada um, em que ordem elas são consultadas e o que a API devolve quando uma falha.

As rotinas que disparam as coletas estão em [Operar as rotinas](../guias/rotinas.md). Para ligar uma fonte nova, siga [Ligar uma fonte de dados](../guias/nova-fonte-de-dados.md).

## Ordem das fontes

### Ativos da B3

A ordem está em [`MarketSourcePolicy`](../../src/CompreiNoTopo.Application/UseCases/Market/MarketSourcePolicy.cs). A API pergunta à primeira e passa à seguinte quando ela não responde ou não tem o ativo.

| Dado | Ordem padrão |
|---|---|
| Cotação e velas | BRAPI, Yahoo, último valor guardado |
| Proventos | BRAPI, B3, Yahoo, CVM |
| Desdobramentos, grupamentos e bonificações | BRAPI, Yahoo |
| Fechamento mensal | COTAHIST da B3, Yahoo |
| Catálogo e busca | BRAPI, catálogo guardado |
| Perfil | BRAPI, Yahoo, último perfil guardado |

`MARKET_B3_PRIMARY` muda tudo de uma vez. Com `yahoo`, o Yahoo passa à frente da BRAPI (em proventos, a B3 passa à frente). Com `brapi`, o fechamento mensal troca o Yahoo pela BRAPI, e o COTAHIST continua primeiro. Vazio mantém a tabela.

Nas velas, um período que a BRAPI não tem em intervalo menor que um dia sai do Yahoo no intervalo pedido.

### Fora da B3

Ações dos EUA, criptomoedas, moedas e índices de fora usam só o Yahoo Finance.

### Macro, Tesouro e mercado

| Dado | Fonte | Na falha |
|---|---|---|
| Selic, CDI, IPCA e PTAX | Séries do Banco Central (SGS) | O último retrato guardado |
| Expectativas do Focus | Olinda, do Banco Central | O último retrato guardado |
| Curvas de juros prefixada e real | BRAPI, a cada 6 horas | A última curva, marcada como `retained` |
| Títulos à venda no Tesouro | Arquivo do Tesouro Transparente; a BRAPI é a reserva | A última lista por até dois dias, `retained`. Depois, lista vazia com `reason` |
| Preço de resgate do Tesouro | Retrato guardado há menos de 12 horas, Tesouro Transparente, Tesouro Direto | O último preço, por até sete dias |
| Índices mensais | Fontes públicas do índice, com o Yahoo no fim. O IFIX começa pela BRAPI | O mês fica sem comparação |
| Fluxo de investidores | Boletim diário da B3 (BDI). Não há outra | A série anterior, `retained` |
| Calendário | Banco Central (Copom), Federal Reserve (FOMC), BRAPI (resultados e subscrições) e Yahoo (resultados nos EUA) | O bloco da fonte que falhou fica de fora |
| Notícias | BRAPI, Google News e Yahoo para quem pede `feedVersion=3`. Versões anteriores recebem Google News e Yahoo | As demais fontes |
| Logos | Endereço do catálogo da BRAPI. Depois, conforme o ativo: CoinCap, BRAPI, FMP e Google S2 | `404`, e o app decide o que desenhar |
| Demonstrativos e informes | CVM no Brasil e SEC nos EUA | Indicador ausente, com a pendência em `issues` |
| Preço do BTC na carteira | Mercado Bitcoin | Ver [Indicadores oficiais](#indicadores-oficiais-e-estimativas-da-carteira) |

## O que acontece quando uma fonte falha

- **Nada é inventado.** Sem fonte e sem valor guardado, a resposta diz que o dado falta e, nas rotas novas, por quê (`reason`).
- **Valor guardado vem com a própria data.** `stale` e `retained` avisam que ele não é de agora.
- **Uma falha não apaga o que havia.** O registro anterior só é trocado por uma leitura aceita.
- **A BRAPI tem cota.** O consumo é contado por dia e por ciclo. Ao chegar ao teto, ou com uma recusa `429`, a API usa a reserva até a pausa acabar. O consumo aparece em `GET /api/v1/admin/system/status`.
- **Uma fonte pode ser desligada** sem novo código. Ver [Desligar uma fonte de mercado](rotinas.md#desligar-uma-fonte-de-mercado).
- **Repetição:** uma vez, e só para leitura. Chamada com a chave da BRAPI não é repetida pela camada comum, porque cada tentativa gasta cota.

## Proventos

A rotina oficial lê a BRAPI e a B3 e guarda os eventos em `market/shared/corporateEvents`. As gravações da carteira usam o que está guardado; só a reconciliação consulta as fontes. Uma janela já confirmada não é regravada sozinha. Quando uma fonte não cobre o período, a lacuna fica registrada como tal, e não como "sem provento". Como interpretar o resultado está em [Segurança, seção Coleta oficial da B3](seguranca.md#coleta-oficial-da-b3).

## Preço diário do Tesouro

Cada título tem um documento em `market/shared/dailyCloses/{symbol}`, com o PU de venda por data em um mapa nativo (`symbol`, `currency`, `source`, `closes`, `updatedAt`). A atualização do arquivo do Tesouro Transparente, no máximo a cada 12 horas, lê os documentos e regrava só os que mudaram. A mesma coleção guarda o fechamento diário das ações lido da BRAPI, bruto e ajustado. A consolidação lê um documento por título do livro, guarda em cache por até seis horas por instância e espera no máximo quatro segundos. Sem documento, o título fica sem preço diário. Um `closes` vazio retira um código que passou a ter dois vencimentos.

## Indicadores da BRAPI

Para ações e FIIs da B3, `GET /api/v1/market/fundamentals/{ticker}` responde com os indicadores da BRAPI. O cálculo da API com CVM e B3 confere cada um e ocupa o lugar do que falta. O job `sync-fundamentals` coleta os dois buscadores a cada seis horas e grava `marketFundamentals/brapi-stocks`, `brapi-fiis` e, para as posições, `brapi-complements`. `checks` marca `divergent` quando a diferença passa de 5%.

O Fundamentus e o Investidor10 continuam sendo coletados pelo job, só para comparação. Nenhum valor deles sai nessa resposta. `GET /api/v1/admin/market/fundamentals/compare` traz as diferenças. A leitura do relatório e o prazo estão em [validacao.md](../../openspec/changes/brapi-fundamentos/validacao.md).

## Indicadores do Fundamentus

A rotina `sync-fundamentals` lê as tabelas públicas de [ações](https://www.fundamentus.com.br/resultado.php) e [fundos](https://www.fundamentus.com.br/fii_resultado.php) e reutiliza cada uma por 24 horas. Nem a inicialização nem uma consulta dispara a leitura. Para desligar só esta fonte, use `fundamentus` em `DISABLED_MARKET_ADAPTERS`. `Fundamentals__Enabled=false`, ou `flags.fundamentalsEnabled` na configuração da plataforma, desliga todos os indicadores.

Os documentos `marketFundamentals/resultado` e `marketFundamentals/fii_resultado` contêm a fonte, horário de coleta UTC, contagem e mapa JSON por ticker. A coleta independe das carteiras. Nenhum ticker de investidor é enviado ao site. Uma tabela com menos de 50 registros ou menos de 80% da cobertura anterior é rejeitada. Em falha, a execução seguinte da rotina tenta de novo, e a tabela anterior fica.

- `GET /api/v1/market/fundamentals/PETR4` não usa esta tabela. Retorna indicadores, classe, fonte e horário de coleta. `stale` indica coleta com 24 horas ou mais. O horário não identifica a data do balanço. Percentuais usam pontos percentuais. A resposta é 404 quando não há registro disponível.
- `GET /api/v1/market/profile/{ticker}` usa somente dados recentes da BRAPI e do cálculo próprio para completar P/L, P/VP e ROE ausentes na mesma classe.
- A cobertura da tabela do Fundamentus depende dos papéis publicados com cotação positiva. Ativos novos na bolsa podem aparecer apenas após uma coleta posterior. A compra não aguarda a coleta.

### Complemento e comparação por ticker

Para cada ação brasileira ou FII em carteira, o job de fundamentos lê também a página do Investidor10. O site recebe apenas o ticker na URL da classe. Não recebe quantidades, preços de compra nem identificação do usuário. A gravação de uma transação não espera por ela.

Os documentos `marketFundamentals/stock-{ticker}` e `marketFundamentals/fii-{ticker}` armazenam no campo JSON as leituras por fonte e seus horários, incluindo nome, razão social, CNPJ numérico com dígitos verificados, LPA e VPA, quando publicados. O resultado consolidado é calculado na leitura. Cada página vale 24 h. Falhas permitem nova tentativa após 6 h. HTTP 403 ou 429 suspende as consultas ao provedor naquela instância durante 6 h. Uma falha não apaga o registro anterior.

Em `GET /api/v1/market/fundamentals/{ticker}`:

- `sources` traz a leitura da BRAPI. `unavailable` traz `brapi` quando ela não tem o ticker e só o cálculo próprio responde. Uma leitura vencida só sai quando não há outra, com `stale=true`.
- `checks` informa o valor por fonte, a fonte escolhida e o estado por indicador. `single` indica uma única leitura. `consistent` indica diferença de até 5% do maior módulo (mínimo de 0,01) entre a BRAPI e o cálculo próprio. Diferenças maiores recebem `divergent`, sem trocar o valor.
- Não se calcula média entre fontes. O perfil usa o cálculo primário recente e pode complementar lacunas com P/L, P/VP, ROE, LPA e VPA da BRAPI.

## Indicadores oficiais e estimativas da carteira

`GET /api/v1/portfolio/fundamentals` exige autenticação e retorna a lista de posições suportadas do titular, incluindo o estado de coleta e as pendências. Não recebe UID pela URL. A resposta é privada e usa `Cache-Control: private, no-store`. As estimativas da carteira usam a mesma revisão dos lançamentos. Uma posição recém-incluída pode aparecer como `pending_collection` até a próxima execução da rotina.

`GET /api/v1/market/fundamentals/{ticker}` oferece a visão pública do instrumento para investidores autorizados. Em ações brasileiras e FIIs, `fundamentals` combina cálculos e leituras auxiliares, `checks` identifica a origem por indicador e `official` detalha o cálculo. Valores retidos aparecem como `withheld`. Para os instrumentos internacionais, BDR, BTC e Tesouro, a rota lê a coleta registrada. RDBs e planos individuais ficam restritos à rota da carteira.

A coleção `officialIndicators` guarda a última leitura pública por classe e símbolo. A rotina reaproveita dados por seis horas e sinaliza dados com mais de 24 horas. Cada relatório traz o método, competência, data de publicação e fechamento quando disponíveis. `metrics` detalha valor, unidade, fórmula e estado. `issues` informa limitações. O horário de coleta não indica a competência do dado. O campo `missing` da sincronização conta posições sem leitura atual da BRAPI nem do cálculo próprio. Uma posição com cadastro recente ainda pode ter campos faltantes.

| Classe | Fonte e regra |
|---|---|
| Ações BR | [CVM ITR](https://dados.cvm.gov.br/dataset/cia_aberta-doc-itr), [DFP](https://dados.cvm.gov.br/dataset/cia_aberta-doc-dfp), composição de capital e fechamento diário da B3. Fluxos de 12 meses usam exercício anterior mais acumulado atual menos comparativo anterior. A leitura pressupõe exercício de janeiro a dezembro. |
| FIIs | [CVM Informe Mensal](https://dados.cvm.gov.br/dataset/fii-doc-inf_mensal) com CNPJ, competência e versão coincidentes, P/VP pelo preço B3. `vacancyPct` é sempre a vacância física, pela área, da BRAPI. A financeira sai em `financialVacancy`, declarada à mão em `Fundamentals:ManagerReports` a partir do relatório do gestor: exige o mesmo CNPJ e vale até o fim do terceiro mês depois do mês de referência. Renove a do BTLG11 a cada relatório. O DY que faltar é completado pela leitura do fundo, com a data em `dividendYieldOrigin`. |
| Stocks EUA e BDRs | [SEC EDGAR](https://www.sec.gov/search-filings/edgar-application-programming-interfaces) por CIK, símbolo verificado e fatos anuais do mesmo formulário e moeda. A última publicação e o exercício processado podem divergir. Não converter LPA ou moeda de recibos sem paridade. A cotação dos EUA vem do provedor de mercado e a do BDR da B3. |
| Cripto | BTC-BRL no Mercado Bitcoin, última negociação consultada. |
| Tesouro | Preço unitário de resgate do Tesouro Transparente ou do Tesouro Direto. |
| Renda Fixa | Contrato percentual do CDI nos lançamentos e série diária 12 do BCB, por lote até o último dia disponível. A estimativa não confirma regras promocionais. Curvas ausentes ou distintas no mesmo título exigem revisão. |
| Previdência / Outros | Soma dos aportes confirmados. Cotas, saldo adquirido e participação patronal dependem do extrato individual. |

Os dados privados de renda fixa e previdência permanecem no livro do titular. A projeção é recalculada em memória com cache de 30 minutos por titular, revisão, classe e ticker. Não há cópia dos saldos em coleções compartilhadas.

- P/L usa lucro atribuível aos controladores e quantidade de ações ao final do período. ROE usa patrimônio médio atribuível. Se a DRE consolidada omite a atribuição, cada parcela ausente exige igualdade entre a DRE individual 3.11 e a coluna Patrimônio Líquido da DMPL consolidada 5.05.01. Para KLBN4 e KLBN11, só a conciliação libera os múltiplos restritos.
- Na ausência de eventos elegíveis da B3, o histórico de proventos do Investidor10 com CNPJ confirmado e pagamento anterior à janela pode produzir taxas provisórias. Janelas sem eventos ficam sem taxa. Uma unit usa o histórico do próprio ticker.
- O ROE anual da SEC usa o patrimônio na véspera do início do exercício. Se o balanço estruturado faltar ou estiver defasado, a API tenta uma série anual do Yahoo Finance para o mesmo símbolo, período esperado e moeda comum. A série recebe a marca `provisional_yahoo_annual`. Receita operacional tem chave própria e os valores são do emissor, sem conversão por recibo.
- A consulta privada mostra `unmatchedWithdrawal` e a data da primeira insuficiência no cálculo FIFO. O campo `manualBalance` preserva o valor informado com data de referência e não corrige o histórico.
- ROIC é um modelo com 66% do EBIT e capital médio. Capital corresponde ao PL consolidado mais empréstimos e financiamentos menos caixa e aplicações circulantes. Excluem-se bancos, holdings e infraestrutura de mercado com restrições registradas no código.
- EV/EBITDA é provisório. O denominador soma depreciação, amortização e exaustão da DVA ao EBIT. O numerador prioriza ações ON e PN por classe, dívida líquida e parcela dos não controladores. Quando indisponível, o valor da firma do Investidor10 só é aceito com CNPJ compatível e sinalização `external_firm_value`.
- `dividendYieldPct` mede direito adquirido, `paidYieldPct` mede pagamento bruto. A janela de 12 meses termina na data do preço. Quando o suplemento da B3 é curto, a conferência usa eventos do Investidor10. Pagamentos de direitos anteriores complementados recebem `cross_checked`. As taxas não substituem o fluxo líquido pessoal.
- Configure `Fundamentals__SecContact` para identificação do responsável pela aplicação à SEC, `Fundamentals__Cik__SIMBOLO` para um CIK com dez dígitos, `Fundamentals__Underlying__BDR` para o papel de origem e `Fundamentals__Cnpj__TICKER` para o CNPJ formatado de uma ação. Os identificadores são conferidos antes de usar os demonstrativos.

Conferido em 2027-01-02.
