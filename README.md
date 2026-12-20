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

> **Opcional (`DADOSDEMERCADO_TOKEN`)**: se utilizar a API paga do Dados de Mercado, crie o secret `DADOSDEMERCADO_TOKEN` no Secret Manager e adicione `DADOSDEMERCADO_TOKEN=DADOSDEMERCADO_TOKEN:latest` em `secrets:` no workflow.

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
