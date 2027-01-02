# Variáveis e segredos

Para quem configura a API, o deploy ou os testes. Ao fim, você sabe o nome de cada variável, para que serve e quem a lê. Nenhum valor aparece aqui.

Como cadastrar e conferir está em [Publicar no Cloud Run](../guias/deploy.md).

## De onde a API tira um valor

Parte das opções pode ser mudada pelo administrador, na configuração da plataforma. Para essas, a ordem é: configuração da plataforma, variável de ambiente, padrão do código. `CONFIG_SOURCE=env` ignora a plataforma, e serve de saída de emergência. A lista das opções está em [`SettingsCatalog`](../../src/CompreiNoTopo.Application/Settings/SettingsCatalog.cs).

Nas variáveis com `__`, os dois sublinhados separam os níveis da configuração do .NET: `Jobs__Role` é `Jobs:Role`.

## Segredos do GitHub

| Nome | Para que serve |
|---|---|
| `GCP_WIF_PROVIDER` | Provedor de identidade federada, usado pelo deploy e pelas rotinas |
| `GCP_SERVICE_ACCOUNT` | Conta que publica |
| `ALLOWED_EMAILS` | Quem pode entrar |
| `ADMIN_EMAILS` | Quem administra. Precisa estar também em `ALLOWED_EMAILS` |
| `MARKET_OFFICIAL_OWNERS` | Titulares cujas posições entram nas coletas. Vira `Market__OfficialOwners`; vazio mantém o da revisão em serviço |
| `API_BASE_URL` | Endereço chamado pelas rotinas quando `JOBS_BASE_URL` não existe |

## Variáveis do GitHub

| Nome | Para que serve |
|---|---|
| `GCP_RUNTIME_SERVICE_ACCOUNT` | Conta que executa a API. O deploy para sem ela |
| `JOBS_BASE_URL` | Endereço do executor de rotinas |
| `PUBLIC_API_ORIGIN` | Origem pública da API. Tem padrão no workflow |
| `CORS_ALLOWED_ORIGINS` | Origens do app na Web |
| `CLOUD_RUN_API_KNOWN_PROXIES` | Proxies confiáveis. Vira `Proxy__KnownProxies` |
| `OAUTH_REDIRECT_URIS` | Retornos OAuth autorizados, em pares cliente=URI |
| `FIREBASE_PROJECT_ID`, `FIREBASE_WEB_API_KEY`, `FIREBASE_APP_ID`, `FIREBASE_AUTH_DOMAIN` | Identificação pública do projeto do Firebase e domínio do login |
| `FIRESTORE_PROJECT_ID`, `FIRESTORE_DATABASE_ID` | Banco da API. Têm padrão no workflow |
| `BDI_ENABLED` | Liga a leitura do boletim da B3. Vira `Market__BdiEnabled`; ligada por padrão |
| `DISABLED_MARKET_ADAPTERS` | Fontes desligadas, separadas por vírgula |
| `MARKET_B3_PRIMARY` | Fonte que vem primeiro para ativos da B3 |
| `CONFIG_SOURCE` | De onde sai a configuração: plataforma ou ambiente |
| `BRAPI_MONTHLY_QUOTA`, `BRAPI_DAILY_BUDGET`, `BRAPI_QUOTE_DAILY_BUDGET`, `BRAPI_RECONCILE_BUDGET` | Tetos de consumo da BRAPI: por ciclo, por dia, para cotações e por reconciliação |
| `BRAPI_BATCH_SIZE`, `BRAPI_MAX_CONCURRENCY` | Tamanho do lote e chamadas simultâneas à BRAPI |

`GCP_PROJECT_ID`, `GCP_REGION` e `CLOUD_RUN_SERVICE` são fixos no próprio workflow do deploy. `GITHUB_TOKEN` e `GH_TOKEN` são o token da própria execução.

## Secret Manager

| Nome | Para que serve | Quem lê |
|---|---|---|
| `OAUTH_JWT_SECRET` | Assina o token OAuth da própria API. Mínimo de 32 caracteres | API |
| `BRAPI_TOKEN` | Chave da BRAPI | API e executor |
| `GEMINI_API_KEY` | Chave do Gemini | API |
| `MARKET_OFFICIAL_OWNERS` | Titulares das coletas | Executor |

`MARKET_SYNC_SECRET` é da autorização antiga das coletas. A API não o lê mais, e o deploy o remove da revisão.

## Só no serviço ou na máquina local

O deploy não define estas variáveis. Ele preserva as que já estão na revisão em serviço.

### Host e acesso

| Nome | Para que serve |
|---|---|
| `PORT` | Porta HTTP. Sem ela, 5080 |
| `ASPNETCORE_ENVIRONMENT` | `Development` libera o Scalar e dispensa as exigências de produção na partida |
| `Jobs__Role` | Papel do processo: `compatibility` (padrão), `http`, `worker` ou `rehearsal` |
| `Security__ScalarEnabled` | Serve o Scalar fora de desenvolvimento |
| `Security__AllowedEmails`, `Security__AdminEmails`, `Security__CorsAllowedOrigins`, `Firebase__*`, `Firestore__*`, `OAuth__JwtSecret` | Forma alternativa das variáveis de mesmo sentido |

### Carteira

| Nome | Para que serve |
|---|---|
| `Portfolio__RequireVersionedCommands` | Exige chave e revisão em todo comando. Ligada em produção em 02/01/2027 |
| `Portfolio__NamedAlerts` | Inclui os alertas do banco nomeado na carteira e na exportação |
| `Portfolio__PauseTransactions`, `Portfolio__PauseImports` | Pausam gravações, sem tirar as consultas |
| `Portfolio__FreezeForMigration` | Congela a API durante um corte de dados |
| `Portfolio__ResetEnabled`, `Portfolio__ApprovedRetentionDays`, `Portfolio__Maintenance` | Zerar a carteira, guarda das cópias e manutenção delas |
| `Portfolio__DisableOpeningCache`, `Portfolio__DisableCommandCache`, `Portfolio__DisableLedgerPagination` | Desligam uma otimização de leitura, para voltar ao caminho completo |
| `CNT_RISK_INPUTS`, `CNT_DISABLE_RISK`, `CNT_DISABLE_FIRE` | Entradas e desligamento dos cálculos de risco e de FIRE |
| `TAX_RECONCILIATION_PRODUCTS` | Produtos que entram na conciliação fiscal |

### Mercado e indicadores

| Nome | Para que serve |
|---|---|
| `MARKET_CATALOG_MODE` | Modo do catálogo de mercado |
| `Market__PauseOfficialPublication` | Suspende a gravação das coletas |
| `Fundamentals__Enabled`, `DISABLED_FUNDAMENTALS` | Desligam todos os indicadores, ou só os listados |
| `Fundamentals__SecContact` | Contato informado à SEC |
| `Fundamentals__Cik__X`, `Fundamentals__Cnpj__X`, `Fundamentals__Underlying__X` | Identidade do emissor de um ativo |
| `Fundamentals__ManagerReports__X` | Vacância financeira declarada pelo gestor de um fundo |
| `GEMINI_PRIMARY_MODEL`, `GEMINI_FALLBACK_MODEL` | Modelos da IA |

### Arquivos de apoio

| Nome | Para que serve |
|---|---|
| `DIVIDEND_ARCHIVE_DIR`, `TWR_PRIVATE_DIR` | Pastas montadas com os arquivos de proventos e de retorno |
| `DIVIDEND_ARCHIVE_SHA256`, `INSTRUMENT_ARCHIVE_SHA256`, `TWR_PRIVATE_SHA256`, `RETURN_EQUITY_SHA256`, `RETURN_PRICE_SHA256`, `RETURN_MONTH_SHA256`, `DAILY_BRL_SHA256` | Hash que cada arquivo precisa ter. Um arquivo diferente é recusado |

## Testes e ferramentas

| Nome | Para que serve |
|---|---|
| `FIRESTORE_EMULATOR_HOST` | Endereço do emulador. Os testes de integração só rodam com ele |
| `CONTRACT_CAPTURE`, `FINANCIAL_FIXTURE` | Onde os testes gravam a captura do contrato e a amostra financeira |
| `BRAPI_PROBE`, `TEST_BDI_LIVE` | Ligam os testes que chamam a BRAPI e a B3 de verdade. Gastam cota e não rodam na CI |
| `OFFICIAL_FIXTURES` | Pasta com arquivos oficiais, para a regressão opcional |
| `E05_MIGRATION_TOKEN` | Identidade temporária da ferramenta de corte em `tools/authority` |
| `CNT_LAYOUT_UID` | Titular da conversão de extrato em `tools/LedgerLayout` |
| `BDI_ROOT`, `APPROVED_REPORT` | Pasta de trabalho e relatório aprovado da carga histórica em `tools/BdiHistory` |

Os demais nomes que aparecem nos testes não precisam de cadastro:

- as que ligam cada grupo de integração (`TEST_*`, `RECOVERY_24`, `ACCEPTANCE_*`, `E01_REPORT`, `E06_DISTRIBUTION`, `LEDGER_PAGES_FIXTURE`, `REQUIRE_LEDGER_CONVERSION`) são definidas por [`verify-integration.ps1`](../../tools/verify-integration.ps1);
- as de ensaio físico e de medição (`PHYSICAL_24`, `SIZE_24`, `STOP_24`, `CROSS_24`, `BENCH_24`, `INTERRUPT_23`) e as de repetição com arquivo local (`INV14_*`, `INV24_REQUIRE_FULL_SCOPE`, `PORTFOLIO_BASELINE`, `COVERAGE_REPORT`, `CNT_ASSET_ORDER_CAPTURE`, `*_EXAMPLE`) ficam fora do PR. Sem elas, o teste é ignorado ou usa dado sintético;
- `CODE` e `NEEDS` são passadas pela própria CI a `tools/ci/changed.cjs`.

Conferido em 2027-01-02.
