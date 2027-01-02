# Comprei no Topo — Backend `.NET 10` + Scalar Sandbox

[Diretrizes de arquitetura](AGENTS.md) · [Autoridade financeira e corte da E05](docs/E05.md) · [Identidade, segurança e ativação](docs/E02.md)

API em **.NET 10 (ASP.NET Core Minimal APIs)** para o app Flutter. A [captura de contrato](docs/E01.md) registra métodos e aliases em uso. O destino de implantação é o Google Cloud Run no projeto `comprei-no-topo-api`, região `us-west2`. Ver [identidade e ativação](docs/E02.md), [retirada das operações manuais](docs/E03.md) e [consulta de extrato](docs/E04.md).

## Principais endpoints

### Autenticação & Sistema
- `GET /.well-known/oauth-authorization-server` — Descoberta OAuth 2.0 (RFC 8414)
- `GET /api/health` — Status operacional da API (público, sem segredos)
- `GET /api/oauth/authorize` — Consentimento OAuth 2.0 + PKCE (`S256`) com login Google/Firebase
- `POST /api/oauth/authorize/issue` — Emissão de código de autorização (requer Firebase JWT allowlisted)
- `POST /api/oauth/token` — Troca PKCE (`S256`) por Access Token JWT (`HS256`)
- `GET /api/auth/me` — Identidade, provedor e escopos do investidor autenticado
- `GET /openapi/v1.json` e `GET /scalar` — Documentação OpenAPI 3.1 + Sandbox interativo Scalar em desenvolvimento ou com ativação explícita

### Mercado & Dados de Mercado (Protegidos por `AllowlistedInvestor`)
- `GET /api/market/quotes` — Cotações ao vivo (Brapi + Yahoo Finance + fallback de mercado)
- `GET /api/market/candles` — Velas OHLCV com suporte intraday e histórico
- `GET /api/market/search` — Busca unificada B3 (Brapi) + EUA/ETFs/Cripto (Yahoo)
- `GET /api/market/catalog` — Catálogo completo B3 + presets globais com paginação e setores
- `GET /api/market/profile/{ticker}` — Perfil fundamentalista completo on-demand + sparkline + eventos
- `GET /api/market/events` — Proventos (dividendos/JCP) e desdobramentos/grupamentos em lote
- `GET /api/market/macro`, `GET /api/market/treasury`, `GET /api/market/investor-flow` — Fontes oficiais (BCB, Tesouro Transparente, B3) e arquivos históricos locais (ETTJ)
- `GET /api/market/financials/{ticker}`, `GET /api/market/fii/{ticker}`, `GET /api/market/screener`, `GET /api/v1/portfolio/exposure` — Contrato publicado; respondem `404` com `reason` até as ondas de [brapi-fundamentos](openspec/changes/brapi-fundamentos/design.md)
- `GET /api/market/ownership/{ticker}`, `GET /api/market/options/{ticker}`, `GET /api/market/options/{ticker}/chain`, `POST /api/v1/admin/alerts/evaluate` — Contrato publicado; respondem `404` com `reason` até as ondas de [brapi-acompanhamento](openspec/changes/brapi-acompanhamento/design.md)
- `GET /api/market/dumps/status` e `GET /api/v1/intelligence/dumps/status` — Estado dos arquivos históricos. Os [comandos encerrados na E03](docs/E03.md) retornam 410 após autorização.
- `GET /api/market/news` — Feed de notícias (Google News BR RSS + Yahoo Finance) com classificação por carteira
- `GET /api/market/logo/{ticker}` — Proxy seguro de logos (CoinCap/Brapi/FMP/Google S2) com sanitizador SVG e cache 24h

### Inteligência Artificial — Gemini (Protegidos por `AllowlistedInvestor`)
Usa só modelos com camada gratuita: `gemini-4-hydrogen` e, se ele falhar, `gemini-3.5-flash-lite`. `GEMINI_PRIMARY_MODEL` e `GEMINI_FALLBACK_MODEL` trocam os modelos. Quando o Google recusa um pedido, o log registra modelo, status e motivo (como `API_KEY_INVALID`), sem a chave nem dados da carteira. Uma recusa da chave ou do projeto responde 503.

- `GET /api/ai/status` — Status dos modelos, circuit breaker e contagem de cache
- `POST /api/ai/analyze-asset` — Análise fundamentalista estruturada (JSON Schema)
- `POST /api/ai/market-briefing` — Resumo diário inteligente de mercado conectado à carteira. Aceita `journey`, um resumo opcional da Travessia sem valores em dinheiro, e pode devolver `journeyNote`, uma nota de até 280 caracteres. Uma nota com valor monetário ou recomendação é omitida
- `POST /api/ai/analyze-import` — Mapeamento inteligente de colunas de planilhas e extratos

---

## Pré-requisitos Locais
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Projeto Firebase configurado (`manifest-camera-vlhpf`)

## Executar localmente

```bash
export ALLOWED_EMAILS="bruno.borghi@gmail.com"
export FIREBASE_PROJECT_ID="manifest-camera-vlhpf"
export FIREBASE_WEB_API_KEY="<sua-web-api-key-publica-do-firebase>"
export FIREBASE_APP_ID="<seu-app-id-do-firebase>"
export BRAPI_TOKEN="<opcional>"
export GEMINI_API_KEY="<opcional>"
dotnet run
```

Abra o **Scalar Sandbox** em:
- `http://localhost:5080/scalar`
- OpenAPI 3.1 JSON: `http://localhost:5080/openapi/v1.json`

---

## CI/CD Automático no Google Cloud Run (WIF)

O workflow `.github/workflows/deploy-cloudrun.yml` valida o build `.NET 10` e realiza o deploy automático no projeto GCP `comprei-no-topo-api` (`us-west2`) a cada `push` na branch `main` (ou disparo manual via `workflow_dispatch`), usando **Workload Identity Federation (WIF)** sem chaves JSON estáticas.

A CI executa em paralelo os testes unitários e quatro grupos de integração (`Recovery`, duas metades de `Workload` e os demais). O check obrigatório `CI (.NET 10 Build & Test)` exige todos e compara os cenários do Workload. O deploy dispensa a repetição somente quando a CI do PR aprovou exatamente o mesmo código, conforme `tools/ci/reuse-verification.cjs`. Em caso de dúvida, executa a verificação completa.

- **CI seletiva:** um PR só de documentação (`docs/`, `openspec/`, Markdown da raiz) roda os verificadores e dispensa o build, os testes .NET e as integrações (`tools/ci/changed.cjs`).
- **Ramo atualizado não é exigido:** um PR pode entrar atrás da `main`. Nesse caso o deploy roda a verificação inteira antes de publicar.
- **Verificação na `main`:** se ela falha, nada é publicado e uma issue `main-quebrada` é aberta; um merge posterior aprovado a fecha (`tools/ci/main-alert.cjs`).
- **Cobertura:** sai do workflow diário `coverage.yml`, que também roda sob demanda, e não mais de cada PR.

Como medir a esteira e os números de partida estão em `docs/esteira.md` do repositório do app.

### 1. Identidades

Siga o [roteiro da E02](docs/E02.md) antes de liberar o deploy. Use o provedor WIF do GitHub para implantação, a conta dedicada para a API e OIDC específico para as coletas. Preserve a separação de acessos. A revisão de produção anterior ainda usa a conta padrão.

### 2. Criar Segredos no Secret Manager (`comprei-no-topo-api`)

```bash
printf '%s' "<seu-oauth-jwt-secret>" | gcloud secrets create OAUTH_JWT_SECRET --data-file=-
printf '%s' "<seu-brapi-token>"      | gcloud secrets create BRAPI_TOKEN --data-file=-
printf '%s' "<sua-gemini-api-key>"   | gcloud secrets create GEMINI_API_KEY --data-file=-
```

### Preço diário do Tesouro

Cada título tem um documento em `market/shared/dailyCloses/{symbol}`, com o PU de venda por data em um mapa nativo (`symbol`, `currency`, `source`, `closes`, `updatedAt`). A atualização do arquivo do Tesouro Transparente, no máximo a cada 12 horas, lê os documentos e regrava só os que mudaram. A consolidação lê um documento por título do livro, guarda em cache por até seis horas por instância e espera no máximo quatro segundos. Sem documento, o título fica sem preço diário. Um `closes` vazio retira um código que passou a ter dois vencimentos.

### Fluxo de investidores da B3

O deploy deste projeto habilita a coleta autorizada do [Boletim Diário da B3](https://arquivos.b3.com.br/bdi/tabelas). Em outros ambientes, habilite `Market__BdiEnabled=true` somente com autorização da B3. Para desligar no Cloud Run, defina a variável de repositório `BDI_ENABLED=false` e publique novamente. A variável de repositório `DISABLED_MARKET_ADAPTERS=flow` pausa a coleta de todas as fontes de fluxo e mantém a leitura do histórico. Ela vale depois de publicar a API e o executor: ver [como desligar uma fonte](docs/E05-rotinas.md#desligar-uma-fonte-de-mercado).

- `sync-investor-flow.yml` dispara após deploy bem-sucedido da main, às 21h35 de segunda a sexta e às 7h35 de terça a sábado (Brasília), além da execução manual. Usa a identidade OIDC exclusiva do workflow em `main` para `POST /api/v1/admin/market/sync-investor-flow`.
- A tabela `SharesInvesVolum` informa compras e vendas acumuladas no mês em milhares de reais. A data efetiva vem do texto da tabela, geralmente dois dias úteis antes do boletim. O saldo de cada pregão é a diferença dos saldos acumulados consecutivos dividida por mil. O primeiro pregão do mês parte de zero. Sem a base anterior, o dia é omitido. O campo `othersMn` inclui instituições financeiras e outros.
- O documento `market/shared/investorFlow/daily` mantém até 2.520 pregões por transação no Firestore da API, com origem por data. O BDI tem prioridade sobre a API opcional e o arquivo histórico. A rota de leitura não dispara a coleta do BDI. O cache de leitura dura cinco minutos por instância.
- O BDI fornece uma janela curta. Para completar períodos antigos, importe pelo painel administrativo o arquivo `investor-flow-5y` em JSONL ou JSONL.zip com saldos diários em R$ milhões (`date`, `foreign`, `institutional`, `individual`, `others`). Valem também os nomes documentados pelo Dados de Mercado. As janelas de 22, 252 e 1.260 pregões permanecem parciais até atingirem a cobertura necessária.
- Confira `latest`, `count`, `source` e `synced` na sincronização. HTTP 503 indica indisponibilidade, pausa ou série defasada. A consulta autenticada `GET /api/market/investor-flow?range=30d` retorna `referenceDate` para o último pregão e `updatedAt` para a atualização. Uma falha conserva a série anterior com `retained=true`.

### 3. Configurar Secrets e Variables no GitHub (`brunoborghi/comprei-no-topo-api`)

Em **Settings → Secrets and variables → Actions**:

| Tipo | Nome | Valor |
| :--- | :--- | :--- |
| **Secret** | `GCP_WIF_PROVIDER` | `projects/<PROJECT_NUMBER>/locations/global/workloadIdentityPools/github-pool/providers/github-provider` |
| **Secret** | `GCP_SERVICE_ACCOUNT` | `github-cloudrun-deployer@comprei-no-topo-api.iam.gserviceaccount.com` |
| **Secret** | `ALLOWED_EMAILS` | Lista separada por vírgula de e-mails autorizados |
| **Variable** | `FIREBASE_PROJECT_ID` | `manifest-camera-vlhpf` |
| **Variable** | `FIREBASE_WEB_API_KEY` | Web API Key pública do projeto Firebase |
| **Variable** | `FIREBASE_APP_ID` | App ID do projeto Firebase |
| **Variable** | `FIREBASE_AUTH_DOMAIN` | Opcional. Domínio do login na página OAuth, sem `https://`. Vazio usa `auth.compreinotopo.borghi.dev.br`. Para voltar ao anterior: `manifest-camera-vlhpf.firebaseapp.com` |
| **Variable** | `CORS_ALLOWED_ORIGINS` | URL HTTPS do Flutter Web no Render (ex.: `https://comprei-no-topo.onrender.com`) |

| **Variable** | `GCP_RUNTIME_SERVICE_ACCOUNT` | Conta de execução da [E02](docs/E02.md), após validação de IAM |
| **Variable** | `PUBLIC_API_ORIGIN` | Origem HTTPS canônica da API |
| **Variable** | `OAUTH_REDIRECT_URIS` | Pares exatos cliente=URI separados por vírgulas para retornos Web autorizados |

O acesso HTTPS ao Cloud Run passa pela autorização da API. A [matriz](src/CompreiNoTopo.Api/Security/access.csv) define cada operação, inclusive as públicas, a emissão OAuth e as três sincronizações.

---

## Clean Architecture (v3.0), Persistência Firestore & RBAC (`admin`)

A solução `CompreiNoTopo.sln` está em migração conforme [as regras de arquitetura](AGENTS.md):
- `src/CompreiNoTopo.Domain` — Entidades puras, enums e `PortfolioConsolidationEngine` (zero dependências externas).
- `src/CompreiNoTopo.Application` — Interfaces (`IPortfolioRepository`, `ISharedMarketRepository`), DTOs e UseCases de Carteira (`Get`, `AddTransaction`, `DeleteTransaction`, `UpdateTargets`, `Import`, `Export`, `Reset`).
- `src/CompreiNoTopo.Infrastructure` — `FirestoreDbFactory` + repositórios Firestore (`Google.Cloud.Firestore` via ADC), Market/Intelligence/Gemini/OAuth+RBAC.
- `src/CompreiNoTopo.Api` — Minimal APIs modularizadas sob `/api/v1/*` com aliases retrocompatíveis `/api/*`.
- `tests/CompreiNoTopo.Tests` — Testes unitários xUnit (`dotnet test CompreiNoTopo.sln`).

### Firestore e acesso administrativo

Os dois bancos já existem. Consulte [E02](docs/E02.md) para conferir projetos, regras, titularidade e validação pelo servidor. O segredo `ADMIN_EMAILS` restringe a administração aos investidores autorizados. As coletas usam identidade própria.

### Indicadores da BRAPI

Para ações e FIIs da B3, `GET /api/v1/market/fundamentals/{ticker}` responde com os indicadores da BRAPI. O cálculo da API com CVM e B3 confere cada um e ocupa o lugar do que falta. O job `sync-fundamentals` coleta os dois buscadores a cada seis horas e grava `marketFundamentals/brapi-stocks`, `brapi-fiis` e, para as posições, `brapi-complements`. `checks` marca `divergent` quando a diferença passa de 5%.

O Fundamentus e o Investidor10 continuam sendo coletados pelo job, só para comparação. Nenhum valor deles sai nessa resposta. `GET /api/v1/admin/market/fundamentals/compare` traz as diferenças. A leitura do relatório e o prazo estão em [validacao.md](openspec/changes/brapi-fundamentos/validacao.md).

### Indicadores do Fundamentus

Com o Firestore configurado, a API coleta as tabelas públicas de [ações](https://www.fundamentus.com.br/resultado.php) e [fundos](https://www.fundamentus.com.br/fii_resultado.php) na inicialização e reutiliza cada tabela por 24 horas. O worker verifica a validade a cada 30 minutos enquanto estiver em execução. Consultas também acionam a verificação, inclusive em instâncias que ficam suspensas. Use `Fundamentals__Enabled=false` para desligar.

Os documentos `marketFundamentals/resultado` e `marketFundamentals/fii_resultado` contêm a fonte, horário de coleta UTC, contagem e mapa JSON por ticker. A coleta independe das carteiras. Nenhum ticker de investidor é enviado ao site. Uma tabela com menos de 50 registros ou menos de 80% da cobertura anterior é rejeitada. Em falha, a instância tenta novamente após 30 minutos.

- `GET /api/v1/market/fundamentals/PETR4` não usa esta tabela. Retorna indicadores, classe, fonte e horário de coleta. `stale` indica coleta com 24 horas ou mais. O horário não identifica a data do balanço. Percentuais usam pontos percentuais. A resposta é 404 quando não há registro disponível.
- `GET /api/v1/market/profile/{ticker}` usa somente dados recentes da BRAPI e do cálculo próprio para completar P/L, P/VP e ROE ausentes na mesma classe.
- A cobertura da tabela do Fundamentus depende dos papéis publicados com cotação positiva. Ativos novos na bolsa podem aparecer apenas após uma coleta posterior. A compra não aguarda a coleta.

#### Complemento e comparação por ticker

Para cada ação brasileira ou FII em carteira, o job de fundamentos lê também a página do Investidor10. O site recebe apenas o ticker na URL da classe. Não recebe quantidades, preços de compra nem identificação do usuário. A coleta complementar também funciona em segundo plano e não bloqueia a gravação de uma transação.

Os documentos `marketFundamentals/stock-{ticker}` e `marketFundamentals/fii-{ticker}` armazenam no campo JSON as leituras por fonte e seus horários, incluindo nome, razão social, CNPJ numérico com dígitos verificados, LPA e VPA, quando publicados. O resultado consolidado é calculado na leitura. Cada página vale 24 h. Falhas permitem nova tentativa após 6 h. HTTP 403 ou 429 suspende as consultas ao provedor naquela instância durante 6 h. Uma falha não apaga o registro anterior.

Em `GET /api/v1/market/fundamentals/{ticker}`:

- `sources` traz a leitura da BRAPI. `unavailable` traz `brapi` quando ela não tem o ticker e só o cálculo próprio responde. Uma leitura vencida só sai quando não há outra, com `stale=true`.
- `checks` informa o valor por fonte, a fonte escolhida e o estado por indicador. `single` indica uma única leitura. `consistent` indica diferença de até 5% do maior módulo (mínimo de 0,01) entre a BRAPI e o cálculo próprio. Diferenças maiores recebem `divergent`, sem trocar o valor.
- Não se calcula média entre fontes. O perfil usa o cálculo primário recente e pode complementar lacunas com P/L, P/VP, ROE, LPA e VPA da BRAPI.

#### Coleta automática das posições

A API acompanha `users/{uid}/assets` no Firestore. A primeira leitura inclui as posições existentes. Alterações posteriores incluem compras, importações e restaurações. A API considera posições ativas do titular nas classes descritas abaixo. Uma posição encerrada sai da atualização automática, preservando o histórico compartilhado. A API reavalia a lista a cada 30 minutos enquanto a instância roda e reutiliza as leituras válidas por ticker.

- Cada sessão autenticada que acessa uma rota de carteira registra o próprio titular para monitoramento na instância. O registro em memória termina quando a instância encerra.
- Para iniciar sem acesso à carteira, configure `Market__OfficialOwners` com UIDs Firebase separados por vírgula. O deploy aceita o secret de repositório `MARKET_OFFICIAL_OWNERS`. Essa lista também define o escopo de descoberta de posições na sincronização oficial. Nenhum UID é enviado aos sites de mercado.
- O workflow `sync-portfolio-fundamentals.yml` chama `POST /api/v1/admin/market/sync-fundamentals` a cada seis horas e permite execução manual. Requer titulares configurados no servidor e identidade OIDC do workflow correspondente em `main`. Retorna as contagens `total` e `missing` (sem leitura recente da BRAPI nem do cálculo próprio). Sem escopo configurado, retorna 503. O agendamento cobre os períodos em que o Cloud Run suspende o processamento de fundo.
- Para testar a carga inicial e as alterações em tempo real, execute os testes com um emulador Firestore descartável em `FIRESTORE_EMULATOR_HOST=127.0.0.1:18631`. O teste usa fontes HTTP simuladas.

### Indicadores oficiais e estimativas da carteira

`GET /api/v1/portfolio/fundamentals` exige autenticação e retorna a lista de posições suportadas do titular, incluindo o estado de coleta e as pendências. Não recebe UID pela URL. A resposta é privada e usa `Cache-Control: private, no-store`. As estimativas da carteira usam a mesma revisão dos lançamentos. Uma posição recém-incluída pode aparecer como `pending_collection` enquanto o worker processa a primeira leitura.

`GET /api/v1/market/fundamentals/{ticker}` oferece a visão pública do instrumento para investidores autorizados. Em ações brasileiras e FIIs, `fundamentals` combina cálculos e leituras auxiliares, `checks` identifica a origem por indicador e `official` detalha o cálculo. Valores retidos aparecem como `withheld`. Para os instrumentos internacionais, BDR, BTC e Tesouro, a rota lê a coleta registrada. RDBs e planos individuais ficam restritos à rota da carteira.

A coleção `officialIndicators` guarda a última leitura pública por classe e símbolo. O worker reaproveita dados por seis horas e sinaliza dados com mais de 24 horas. Cada relatório traz o método, competência, data de publicação e fechamento quando disponíveis. `metrics` detalha valor, unidade, fórmula e estado. `issues` informa limitações. O horário de coleta não indica a competência do dado. O campo `missing` da sincronização conta posições sem cobertura recente, incluindo as fontes secundárias. Uma posição com cadastro recente ainda pode ter campos faltantes.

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

Para a regressão opcional de 23/12/2026, `OFFICIAL_FIXTURES` aponta para uma pasta local com ZIPs públicos `itr.bin`, `old.bin`, `dfp.bin`, `fii.bin`, `b3.bin` (ITR 2026, ITR 2025, DFP 2025, informe mensal 2026 e COTAHIST diário), `PETR.json` e `VGIP.json` da B3, páginas `iPETR4.html`, `iVGIP11.html`, `iUNIP6.html` do Investidor10 e Company Facts da Alphabet em `sec.bin`. Os arquivos opcionais `sec{CIK}.bin` ampliam a checagem. Sem essa variável os testes determinísticos usam dados sintéticos.
