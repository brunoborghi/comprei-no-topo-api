# Publicar no Cloud Run

Para quem configura ou confere a publicação da API. Ao fim, você sabe o que o deploy faz e o que precisa existir no Google Cloud e no GitHub.

## O que o deploy faz

O workflow `.github/workflows/deploy-cloudrun.yml` valida o build `.NET 10` e realiza o deploy automático no projeto GCP `comprei-no-topo-api` (`us-west2`) a cada `push` na branch `main` (ou disparo manual via `workflow_dispatch`), usando **Workload Identity Federation (WIF)** sem chaves JSON estáticas.

O deploy reaproveita a CI do PR quando ela aprovou exatamente o mesmo código. Os detalhes estão em [Entregar uma mudança](entregar.md#o-que-a-ci-roda). A conferência da revisão antes e depois de receber tráfego está em [Aceite e manutenção](../arquitetura/aceite-e-manutencao.md#verificação-anterior-à-promoção).

## Passos

### 1. Identidades

Siga o [roteiro da E02](../arquitetura/seguranca.md) antes de liberar o deploy. Use o provedor WIF do GitHub para implantação, a conta dedicada para a API e OIDC específico para as coletas. Preserve a separação de acessos. A revisão de produção anterior ainda usa a conta padrão.

### 2. Criar os segredos no Secret Manager (`comprei-no-topo-api`)

```bash
printf '%s' "<seu-oauth-jwt-secret>" | gcloud secrets create OAUTH_JWT_SECRET --data-file=-
printf '%s' "<seu-brapi-token>"      | gcloud secrets create BRAPI_TOKEN --data-file=-
printf '%s' "<sua-gemini-api-key>"   | gcloud secrets create GEMINI_API_KEY --data-file=-
```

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
| **Variable** | `GCP_RUNTIME_SERVICE_ACCOUNT` | Conta de execução da [E02](../arquitetura/seguranca.md), após validação de IAM |
| **Variable** | `PUBLIC_API_ORIGIN` | Origem HTTPS canônica da API |
| **Variable** | `OAUTH_REDIRECT_URIS` | Pares exatos cliente=URI separados por vírgulas para retornos Web autorizados |

As demais variáveis lidas pelo deploy estão no próprio `.github/workflows/deploy-cloudrun.yml`. As que ligam e desligam coletas estão em [Operar as rotinas](rotinas.md).

### 4. Firestore e acesso administrativo

Os dois bancos já existem. Consulte [E02](../arquitetura/seguranca.md) para conferir projetos, regras, titularidade e validação pelo servidor. O segredo `ADMIN_EMAILS` restringe a administração aos investidores autorizados. As coletas usam identidade própria.

### 5. Modelos da IA

Usa só modelos com camada gratuita: `gemini-4-hydrogen` e, se ele falhar, `gemini-3.5-flash-lite`. `GEMINI_PRIMARY_MODEL` e `GEMINI_FALLBACK_MODEL` trocam os modelos. Quando o Google recusa um pedido, o log registra modelo, status e motivo (como `API_KEY_INVALID`), sem a chave nem dados da carteira. Uma recusa da chave ou do projeto responde 503.

## Como conferir

Acompanhe a execução de `deploy-cloudrun.yml` até o fim. Se a verificação falha, nada é publicado.

O acesso HTTPS ao Cloud Run passa pela autorização da API. A [matriz](../../src/CompreiNoTopo.Api/Security/access.csv) define cada operação, inclusive as públicas, a emissão OAuth e as três sincronizações.

Conferido em 2027-01-02.
