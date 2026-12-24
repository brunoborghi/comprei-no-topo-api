# Comprei no Topo — Backend `.NET 10` + Scalar Sandbox

Implementação completa em **.NET 10 (ASP.NET Core Minimal APIs)** com **100% de paridade de endpoints (1:1)** com o contrato `openspec/contracts/openapi.yaml`, pronta para execução local e deploy automatizado no **Google Cloud Run** (projeto GCP `comprei-no-topo-api`, região `us-west2`).

## Endpoints Portados (100% de Paridade)

### Autenticação & Sistema
- `GET /.well-known/oauth-authorization-server` — Descoberta OAuth 2.0 (RFC 8414)
- `GET /api/health` — Status operacional da API (público, sem segredos)
- `GET /api/oauth/authorize` — Consentimento OAuth 2.0 + PKCE (`S256`) com login Google/Firebase
- `POST /api/oauth/authorize/issue` — Emissão de código de autorização (requer Firebase JWT allowlisted)
- `POST /api/oauth/token` — Troca PKCE (`S256`) por Access Token JWT (`HS256`)
- `GET /api/auth/me` — Identidade, provedor e escopos do investidor autenticado
- `GET /openapi/v1.json` e `GET /scalar` — Documentação OpenAPI 3.1 + Sandbox interativo Scalar

### Mercado & Dados de Mercado (Protegidos por `AllowlistedInvestor`)
- `GET /api/market/quotes` — Cotações ao vivo (Brapi + Yahoo Finance + fallback de mercado)
- `GET /api/market/candles` — Velas OHLCV com suporte intraday e histórico
- `GET /api/market/search` — Busca unificada B3 (Brapi) + EUA/ETFs/Cripto (Yahoo)
- `GET /api/market/catalog` — Catálogo completo B3 + presets globais com paginação e setores
- `GET /api/market/profile/{ticker}` — Perfil fundamentalista completo on-demand + sparkline + eventos
- `GET /api/market/events` — Proventos (dividendos/JCP) e desdobramentos/grupamentos em lote
- `GET /api/market/macro`, `GET /api/market/treasury`, `GET /api/market/investor-flow`, `GET /api/market/financials/{ticker}` — Motor híbrido Dados de Mercado (CVM 10a, Focus, ETTJ, Tesouro, Fluxo B3)
- `GET /api/market/dumps/status` e `POST /api/market/dumps/ingest` — Ingestão de dumps semanais
- `GET /api/market/news` — Feed de notícias (Google News BR RSS + Yahoo Finance) com classificação por carteira
- `GET /api/market/logo/{ticker}` — Proxy seguro de logos (CoinCap/Brapi/FMP/Google S2) com sanitizador SVG e cache 24h

### Inteligência Artificial — Gemini (Protegidos por `AllowlistedInvestor`)
- `GET /api/ai/status` — Status dos modelos, circuit breaker e contagem de cache
- `POST /api/ai/analyze-asset` — Análise fundamentalista estruturada (JSON Schema)
- `POST /api/ai/market-briefing` — Resumo diário inteligente de mercado conectado à carteira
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

### 1. Bootstrap no Google Cloud (`gcloud`)

Execute uma única vez autenticado no projeto `comprei-no-topo-api`:

```bash
export PROJECT_ID="comprei-no-topo-api"
export REGION="us-west2"
export GITHUB_REPO="brunoborghi/comprei-no-topo-api"
export SA_NAME="github-cloudrun-deployer"
export SA_EMAIL="${SA_NAME}@${PROJECT_ID}.iam.gserviceaccount.com"

gcloud config set project "${PROJECT_ID}"

# Habilitar APIs necessárias
gcloud services enable \
  run.googleapis.com \
  cloudbuild.googleapis.com \
  artifactregistry.googleapis.com \
  secretmanager.googleapis.com \
  iamcredentials.googleapis.com

# Criar Service Account de deploy
gcloud iam service-accounts create "${SA_NAME}" \
  --display-name="GitHub Actions Cloud Run Deployer"

# Papéis IAM mínimos para gcloud run deploy --source .
for ROLE in \
  roles/run.admin \
  roles/iam.serviceAccountUser \
  roles/cloudbuild.builds.editor \
  roles/artifactregistry.writer \
  roles/storage.admin \
  roles/secretmanager.secretAccessor; do
  gcloud projects add-iam-policy-binding "${PROJECT_ID}" \
    --member="serviceAccount:${SA_EMAIL}" \
    --role="${ROLE}"
done

# Criar Workload Identity Pool + Provider OIDC para GitHub Actions
gcloud iam workload-identity-pools create "github-pool" \
  --location="global" \
  --display-name="GitHub Actions Pool"

gcloud iam workload-identity-pools providers create-oidc "github-provider" \
  --location="global" \
  --workload-identity-pool="github-pool" \
  --display-name="GitHub Actions Provider" \
  --issuer-uri="https://token.actions.githubusercontent.com" \
  --attribute-mapping="google.subject=assertion.sub,attribute.actor=assertion.actor,attribute.repository=assertion.repository,attribute.repository_owner=assertion.repository_owner" \
  --attribute-condition="assertion.repository == '${GITHUB_REPO}'"

# Obter o PROJECT_NUMBER e vincular o repositório à Service Account
export PROJECT_NUMBER=$(gcloud projects describe "${PROJECT_ID}" --format="value(projectNumber)")

gcloud iam service-accounts add-iam-policy-binding "${SA_EMAIL}" \
  --role="roles/iam.workloadIdentityUser" \
  --member="principalSet://iam.googleapis.com/projects/${PROJECT_NUMBER}/locations/global/workloadIdentityPools/github-pool/attribute.repository/${GITHUB_REPO}"

# Valor para cadastrar no Secret GCP_WIF_PROVIDER do GitHub:
echo "projects/${PROJECT_NUMBER}/locations/global/workloadIdentityPools/github-pool/providers/github-provider"
```

### 2. Criar Segredos no Secret Manager (`comprei-no-topo-api`)

```bash
printf '%s' "<seu-oauth-jwt-secret>" | gcloud secrets create OAUTH_JWT_SECRET --data-file=-
printf '%s' "<seu-brapi-token>"      | gcloud secrets create BRAPI_TOKEN --data-file=-
printf '%s' "<sua-gemini-api-key>"   | gcloud secrets create GEMINI_API_KEY --data-file=-
```

> **Opcional**. Para usar o Dados de Mercado, indique em `vars.DADOSDEMERCADO_SECRET` o nome do segredo no Secret Manager. O deploy o vincula à variável `DADOSDEMERCADO_API_TOKEN`. O BDI funciona sem essa chave.

### Fluxo de investidores da B3

O deploy deste projeto habilita a coleta autorizada do [Boletim Diário da B3](https://arquivos.b3.com.br/bdi/tabelas). Em outros ambientes, habilite `Market__BdiEnabled=true` somente com autorização da B3. Para desligar no Cloud Run, defina a variável de repositório `BDI_ENABLED=false` e publique novamente. `DISABLED_MARKET_ADAPTERS=flow` pausa a coleta de todas as fontes de fluxo e mantém a leitura do histórico.

- `sync-investor-flow.yml` dispara após deploy bem-sucedido da main, às 21h35 de segunda a sexta e às 7h35 de terça a sábado (Brasília), além da execução manual na main. O BDI retornou HTTP 403 a partir de us-west2. A rotina usa a identidade federada do deploy para iniciar uma execução curta do Cloud Build em São Paulo (`southamerica-east1`), sem enviar código nem credenciais da API. Executa a imagem publicada com `--sync-bdi`, sem iniciar o servidor ou os demais serviços. A identidade de execução precisa ler a imagem e gravar no Firestore. Confira nos logs do build a linha `BDI source=...`. Aplicam-se as cotas e os custos do Google Cloud.
- Para repetir, acione **Sincronizar fluxo de investidores B3** em Actions. A rota administrativa `POST /api/v1/admin/market/sync-investor-flow` com `X-Sync-Secret` ou JWT de administrador depende de acesso ao BDI a partir da região da própria API.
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
| **Secret** | `ALLOWED_EMAILS` | Lista separada por vírgula de e-mails autorizados (ex.: `bruno.borghi@gmail.com`) |
| **Variable** | `FIREBASE_PROJECT_ID` | `manifest-camera-vlhpf` |
| **Variable** | `FIREBASE_WEB_API_KEY` | Web API Key pública do projeto Firebase |
| **Variable** | `FIREBASE_APP_ID` | App ID do projeto Firebase |
| **Variable** | `CORS_ALLOWED_ORIGINS` | URL HTTPS do Flutter Web no Render (ex.: `https://comprei-no-topo.onrender.com`) |

> Nota: `--allow-unauthenticated` no Cloud Run apenas permite que o tráfego HTTPS chegue ao container; toda rota `/api/*` (exceto `/api/health` e `/api/oauth/*`) é protegida internamente pela policy `AllowlistedInvestor` (Bearer JWT + Allowlist).

---

## Clean Architecture (v3.0), Persistência Firestore & RBAC (`admin`)

A solução `CompreiNoTopo.sln` segue Clean Architecture estrita:
- `src/CompreiNoTopo.Domain` — Entidades puras, enums e `PortfolioConsolidationEngine` (zero dependências externas).
- `src/CompreiNoTopo.Application` — Interfaces (`IPortfolioRepository`, `ISharedMarketRepository`), DTOs e UseCases de Carteira (`Get`, `AddTransaction`, `DeleteTransaction`, `UpdateTargets`, `Import`, `Export`, `Reset`).
- `src/CompreiNoTopo.Infrastructure` — `FirestoreDbFactory` + repositórios Firestore (`Google.Cloud.Firestore` via ADC), Market/Intelligence/Gemini/OAuth+RBAC.
- `src/CompreiNoTopo.Api` — Minimal APIs modularizadas sob `/api/v1/*` com aliases retrocompatíveis `/api/*`.
- `tests/CompreiNoTopo.Tests` — Testes unitários xUnit (`dotnet test CompreiNoTopo.sln`).

### Provisionar Firestore Nativo no projeto `comprei-no-topo-api` (us-west2)

Execute uma única vez no PowerShell (o Cloud Run acessa nativamente via ADC no mesmo projeto, sem IAM cross-project e sem chaves JSON):

```powershell
gcloud services enable firestore.googleapis.com --project=comprei-no-topo-api

gcloud firestore databases create `
  --project=comprei-no-topo-api `
  --location=us-west2 `
  --type=firestore-native

gcloud projects add-iam-policy-binding comprei-no-topo-api `
  --member="serviceAccount:213953763714-compute@developer.gserviceaccount.com" `
  --role="roles/datastore.user"
```

### Secret adicional no GitHub (`brunoborghi/comprei-no-topo-api`)
- **`ADMIN_EMAILS`** (Secret): e-mails com permissão `admin` para `/api/v1/admin/*` e ingestão de dumps (ex.: `bruno.borghi@gmail.com`).

### Regras recomendadas no Firestore (`firestore.rules`)

```javascript
rules_version = '2';
service cloud.firestore {
  match /databases/{database}/documents {
    // Dados globais compartilhados: leitura autenticada, escrita EXCLUSIVA da API .NET 10 (AdminInvestor)
    match /system/{doc=**} {
      allow read: if request.auth != null;
      allow write: if false;
    }
    match /market/{doc=**} {
      allow read: if request.auth != null;
      allow write: if false;
    }
    // Dados privados da carteira: isolamento estrito por ownerId == uid
    match /users/{userId}/{doc=**} {
      allow read, write: if request.auth != null && request.auth.uid == userId;
    }
  }
}
```

### Indicadores do Fundamentus

Com o Firestore configurado, a API coleta as tabelas públicas de [ações](https://www.fundamentus.com.br/resultado.php) e [fundos](https://www.fundamentus.com.br/fii_resultado.php) na inicialização e reutiliza cada tabela por 24 horas. O worker verifica a validade a cada 30 minutos enquanto estiver em execução. Consultas também acionam a verificação, inclusive em instâncias que ficam suspensas. Use `Fundamentals__Enabled=false` para desligar.

Os documentos `marketFundamentals/resultado` e `marketFundamentals/fii_resultado` contêm a fonte, horário de coleta UTC, contagem e mapa JSON por ticker. A coleta independe das carteiras. Nenhum ticker de investidor é enviado ao site. Uma tabela com menos de 50 registros ou menos de 80% da cobertura anterior é rejeitada. Em falha, a instância tenta novamente após 30 minutos.

- `GET /api/v1/market/fundamentals/PETR4` retorna indicadores, classe, fonte e horário de coleta. `stale` indica coleta com 24 horas ou mais. O horário não identifica a data do balanço. Percentuais usam pontos percentuais. A resposta é 404 quando não há registro disponível.
- `GET /api/v1/market/profile/{ticker}` usa somente dados recentes para completar P/L, P/VP e ROE ausentes na mesma classe. O dividend yield do site fica separado do cálculo de 365 dias da API.
- A cobertura da tabela do Fundamentus depende dos papéis publicados com cotação positiva. Ativos novos na bolsa podem aparecer apenas após uma coleta posterior. A compra não aguarda a coleta.

#### Complemento e comparação por ticker

Ao consultar o perfil de uma ação brasileira ou FII, ou consultar indicadores de um ticker identificado nas tabelas do Fundamentus, a API consulta também as páginas do Investidor10 e do Status Invest. Esses sites recebem apenas o ticker na URL da classe. Não recebem quantidades, preços de compra nem identificação do usuário. A coleta complementar também funciona em segundo plano e não bloqueia a gravação de uma transação.

Os documentos `marketFundamentals/stock-{ticker}` e `marketFundamentals/fii-{ticker}` armazenam no campo JSON as leituras por fonte e seus horários, incluindo nome, razão social, CNPJ numérico com dígitos verificados, LPA e VPA, quando publicados. O resultado consolidado é calculado na leitura. Cada página vale 24 h. Falhas permitem nova tentativa após 6 h. HTTP 403 ou 429 suspende as consultas ao provedor naquela instância durante 6 h. Uma falha não apaga o registro anterior.

Em `GET /api/v1/market/fundamentals/{ticker}`:

- `sources` traz as leituras usadas e `unavailable` lista provedores complementares sem leitura recente. Se todas estiverem vencidas, só a mais recente é exibida com `stale=true`.
- `checks` informa o valor por fonte, a fonte escolhida e o estado por indicador. `single` indica uma única leitura. `consistent` indica diferença entre máximo e mínimo de até 0,5 ponto percentual para taxas ou 5% do maior módulo para os demais indicadores (mínimo de 0,01). Diferenças maiores recebem `divergent`. Datas e metodologias podem variar, especialmente no dividend yield.
- Para métricas compatíveis, a prioridade é o cálculo da API com fontes primárias. As fontes complementares seguem a ordem Fundamentus, Investidor10 e Status Invest. Não se calcula média entre fontes. Com CNPJs válidos conflitantes, `identityStatus=conflict` e apenas dados do Fundamentus podem preencher o resultado consolidado. O perfil usa o cálculo primário recente e pode complementar lacunas com P/L, P/VP, ROE, LPA e VPA da coleta secundária.

#### Coleta automática das posições

A API acompanha `users/{uid}/assets` no Firestore. A primeira leitura inclui as posições existentes. Alterações posteriores incluem compras, importações e restaurações. A API considera posições ativas do titular nas classes descritas abaixo. Uma posição encerrada sai da atualização automática, preservando o histórico compartilhado. A API reavalia a lista a cada 30 minutos enquanto a instância roda e reutiliza as leituras válidas por ticker.

- Cada sessão autenticada que acessa uma rota de carteira registra o próprio titular para monitoramento na instância. O registro em memória termina quando a instância encerra.
- Para iniciar sem acesso à carteira, configure `Market__OfficialOwners` com UIDs Firebase separados por vírgula. O deploy aceita o secret de repositório `MARKET_OFFICIAL_OWNERS`. Essa lista também define o escopo de descoberta de posições na sincronização oficial. Nenhum UID é enviado aos sites de mercado.
- O workflow `sync-portfolio-fundamentals.yml` chama `POST /api/v1/admin/market/sync-fundamentals` a cada seis horas e permite execução manual. Requer titulares configurados no servidor e o secret `MARKET_SYNC_SECRET` correspondente ao do Cloud Run. O endpoint também aceita um token de administrador. Retorna as contagens `total` e `missing` (sem leitura recente de nenhuma fonte). Sem escopo configurado, retorna 503. O agendamento cobre os períodos em que o Cloud Run suspende o processamento de fundo.
- Para testar a carga inicial e as alterações em tempo real, execute os testes com um emulador Firestore descartável em `FIRESTORE_EMULATOR_HOST=127.0.0.1:18631`. O teste usa fontes HTTP simuladas.

### Indicadores oficiais e estimativas da carteira

`GET /api/v1/portfolio/fundamentals` exige autenticação e retorna a lista de posições suportadas do titular, incluindo o estado de coleta e as pendências. Não recebe UID pela URL. A resposta é privada e usa `Cache-Control: private, no-store`. As estimativas da carteira usam a mesma revisão dos lançamentos. Uma posição recém-incluída pode aparecer como `pending_collection` enquanto o worker processa a primeira leitura.

`GET /api/v1/market/fundamentals/{ticker}` oferece a visão pública do instrumento para investidores autorizados. Em ações brasileiras e FIIs, `fundamentals` combina cálculos e leituras auxiliares, `checks` identifica a origem por indicador e `official` detalha o cálculo. Valores retidos aparecem como `withheld`. Para os instrumentos internacionais, BDR, BTC e Tesouro, a rota lê a coleta registrada. RDBs e planos individuais ficam restritos à rota da carteira.

A coleção `officialIndicators` guarda a última leitura pública por classe e símbolo. O worker reaproveita dados por seis horas e sinaliza dados com mais de 24 horas. Cada relatório traz o método, competência, data de publicação e fechamento quando disponíveis. `metrics` detalha valor, unidade, fórmula e estado. `issues` informa limitações. O horário de coleta não indica a competência do dado. O campo `missing` da sincronização conta posições sem cobertura recente, incluindo as fontes secundárias. Uma posição com cadastro recente ainda pode ter campos faltantes.

| Classe | Fonte e regra |
|---|---|
| Ações BR | [CVM ITR](https://dados.cvm.gov.br/dataset/cia_aberta-doc-itr), [DFP](https://dados.cvm.gov.br/dataset/cia_aberta-doc-dfp), composição de capital e fechamento diário da B3. Fluxos de 12 meses usam exercício anterior mais acumulado atual menos comparativo anterior. A leitura pressupõe exercício de janeiro a dezembro. |
| FIIs | [CVM Informe Mensal](https://dados.cvm.gov.br/dataset/fii-doc-inf_mensal) com CNPJ, competência e versão coincidentes, P/VP pelo preço B3. Relatório gerencial revisto em `Fundamentals:ManagerReports` só vale com o mesmo CNPJ e mês. O dado de vacância do BTLG11 precisa ser renovado manualmente a cada informe. |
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
