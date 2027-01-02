# Publicar no Cloud Run

Para quem configura ou confere a publicação da API. Ao fim, você sabe o que o deploy faz e o que precisa existir no Google Cloud e no GitHub.

## O que o deploy faz

Cada push na `main`, ou um disparo manual a partir dela, roda `.github/workflows/deploy-cloudrun.yml`. O serviço é o `comprei-no-topo-api-dotnet10`, no projeto `comprei-no-topo-api`, em `us-west2`. A autenticação é por **Workload Identity Federation (WIF)**, sem chave JSON.

1. **Verifica.** Reaproveita a CI do PR quando ela aprovou exatamente o mesmo código. Senão, roda a CI inteira. Ver [Entregar uma mudança](entregar.md#o-que-a-ci-roda).
2. **Publica sem tráfego.** A revisão nova sobe com uma etiqueta própria. O script confere identidade, variáveis e segredos.
3. **Testa a revisão.** Saúde, proxies, CORS da origem do app e recusa de chamada anônima.
4. **Promove e testa de novo.** Se falhar, o tráfego volta à revisão anterior.
5. **Avisa.** Se a verificação da `main` falhou, nada é publicado e uma issue `main-quebrada` é aberta.

O script é [`cloud_run.py`](../../tools/deploy/cloud_run.py). As variáveis que não vêm do GitHub são copiadas da revisão em serviço. A conferência detalhada está em [Aceite e manutenção](../arquitetura/aceite-e-manutencao.md#verificação-anterior-à-promoção).

O deploy não atualiza o executor de rotinas. Ver [Operar as rotinas](rotinas.md#executor).

## Passos

### 1. Identidades

Siga o [roteiro da E02](../arquitetura/seguranca.md) antes de liberar o deploy. Use o provedor WIF do GitHub para implantação, a conta dedicada para a API e OIDC específico para as coletas. Preserve a separação de acessos: o deploy para se a conta de execução não for a dedicada, ou se for a mesma do deploy.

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
| **Secret** | `ADMIN_EMAILS` | Lista separada por vírgula de administradores, todos presentes em `ALLOWED_EMAILS` |
| **Secret** | `MARKET_OFFICIAL_OWNERS` | Titulares das coletas. Vazio mantém os da revisão em serviço |
| **Variable** | `FIREBASE_PROJECT_ID` | Opcional. Vazio usa `manifest-camera-vlhpf` |
| **Variable** | `FIREBASE_WEB_API_KEY` | Web API Key pública do projeto Firebase |
| **Variable** | `FIREBASE_APP_ID` | App ID do projeto Firebase |
| **Variable** | `FIREBASE_AUTH_DOMAIN` | Opcional. Domínio do login na página OAuth, sem `https://`. Vazio usa `auth.compreinotopo.borghi.dev.br`. Para voltar ao anterior: `manifest-camera-vlhpf.firebaseapp.com` |
| **Variable** | `CORS_ALLOWED_ORIGINS` | Origens exatas do app na Web, separadas por vírgula. Precisa incluir `https://comprei-no-topo-web.onrender.com`; `*` é recusado |
| **Variable** | `GCP_RUNTIME_SERVICE_ACCOUNT` | `cnt-api-runtime@comprei-no-topo-api.iam.gserviceaccount.com`, após a validação de IAM da [E02](../arquitetura/seguranca.md) |
| **Variable** | `PUBLIC_API_ORIGIN` | Opcional. Origem HTTPS canônica da API, sem caminho. Vazio usa o endereço do Cloud Run |
| **Variable** | `OAUTH_REDIRECT_URIS` | Pares exatos cliente=URI separados por vírgulas para retornos Web autorizados |

A lista completa, com as variáveis opcionais da BRAPI, das fontes e do banco, está em [Variáveis e segredos](../referencia/variaveis-e-segredos.md). As que ligam e desligam coletas estão em [Operar as rotinas](rotinas.md).

### 4. Firestore e acesso administrativo

Os dois bancos já existem. Consulte [E02](../arquitetura/seguranca.md) para conferir projetos, regras, titularidade e validação pelo servidor. O segredo `ADMIN_EMAILS` restringe a administração aos investidores autorizados. As coletas usam identidade própria.

### 5. Modelos da IA

Usa só modelos com camada gratuita: `gemini-4-hydrogen` e, se ele falhar, `gemini-3.5-flash-lite`. Para trocar, use a configuração da plataforma, que vale primeiro, ou `GEMINI_PRIMARY_MODEL` e `GEMINI_FALLBACK_MODEL`. Quando o Google recusa um pedido, o log registra modelo, status e motivo (como `API_KEY_INVALID`), sem a chave nem dados da carteira. Uma recusa da chave ou do projeto responde 503.

## Como conferir

Acompanhe a execução de `deploy-cloudrun.yml` até o fim. Se a verificação falha, nada é publicado.

O acesso HTTPS ao Cloud Run passa pela autorização da API. A [matriz](../../src/CompreiNoTopo.Api/Security/access.csv) define cada operação, inclusive as públicas, a emissão OAuth e as quatro rotas de tarefa.

Conferido em 2027-01-02.
