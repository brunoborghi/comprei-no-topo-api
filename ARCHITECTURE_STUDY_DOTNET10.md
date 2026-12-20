# Estudo Arquitetural — Migração / Convivência com Backend `.NET 10` + Scalar

## 1. Objetivo

Avaliar a viabilidade técnica e operacional de utilizar **.NET 10 (ASP.NET Core Minimal APIs)** com **Scalar (`Scalar.AspNetCore`)** como backend principal do **Comprei no Topo** no Google Cloud Run, mantendo 100% de compatibilidade com o contrato `openspec/contracts/openapi.yaml`, com o app **Flutter** e com o protótipo **Web (AI Studio)**.

---

## 2. Comparativo Técnico: Node.js (Express) vs .NET 10 (Minimal APIs)

| Critério | Node.js / Express (`server.ts` atual) | `.NET 10` Minimal APIs (`backend-dotnet/`) |
| :--- | :--- | :--- |
| **Execução no AI Studio Preview** | Nativa (porta 3000 + Vite HMR/SPA) | Não executa dentro do container Node do AI Studio; roda localmente (`dotnet run`) e no **Cloud Run** |
| **OpenAPI 3.1 + Scalar** | Requer YAML manual + `@scalar/express-api-reference` | **Nativo** via `Microsoft.AspNetCore.OpenApi` + `Scalar.AspNetCore` com geração automática tipada e UI em `/scalar` |
| **OAuth 2.0 + Firebase JWT** | `jose` (JWKS remoto + validação manual) | **Middleware nativo** `AddJwtBearer` com descoberta OIDC automática, cache de JWKS, Policies (`AllowlistedInvestor`) e Claims tipadas |
| **Performance & Concorrência** | Single-threaded event loop (ótimo para I/O) | Multi-threaded Kestrel + `HttpClientFactory` + `System.Text.Json` source-gen + `Microsoft.Extensions.Http.Resilience` (Polly) |
| **Cold Start no Cloud Run** | ~400ms – 900ms | ~350ms – 700ms (container `aspnet:10.0-noble-chiseled`), ou `<120ms` com Native AOT |
| **Memória em produção** | ~120MB – 220MB | ~70MB – 140MB (imagem chiseled sem shell, menor superfície de ataque) |
| **Rate Limiting & Segurança** | Implementação manual em memória | **Nativo** via `Microsoft.AspNetCore.RateLimiting` (Fixed/Sliding Window, Partitioned por IP/UID) |
| **Custo de Manutenção** | 1 repositório unificado (Web + API em TypeScript) | Dois runtimes sincronizados pelo contrato único `openspec/contracts/openapi.yaml` |

---

## 3. Veredito e Estratégia Recomendada

**Vale a pena usar `.NET 10` + Scalar em produção no Cloud Run?**
**Sim — especialmente para o app Flutter e integrações de API externas**, pelos seguintes motivos:
1. **Segurança padronizada de fábrica**: `AddJwtBearer` + `AuthorizationPolicies` + `AddRateLimiter` + containers *chiseled* (distroless) reduzem drasticamente o risco de falhas de configuração em produção.
2. **Developer Experience de primeira classe com Scalar**: No `.NET 10`, `MapOpenApi()` gera OpenAPI 3.1 nativo a partir dos tipos C# e `MapScalarApiReference("/scalar")` oferece um sandbox interativo moderno com suporte completo a **OAuth 2.0 PKCE (`S256`)** e **Bearer JWT**.
3. **Contrato único como fonte de verdade**: Como Web, Flutter, Node.js e `.NET 10` respeitam o mesmo `openspec/contracts/openapi.yaml`, você pode:
   - Usar o **Node.js** para evoluir a UI e prototipar rápido no **AI Studio Preview**;
   - Publicar o projeto **`backend-dotnet/`** no **Google Cloud Run** e apontar o Flutter (`--dart-define=API_BASE_URL=https://sua-api-dotnet.run.app`) para ele sem alterar uma única linha de regra de negócio no Flutter.

---

## 4. Arquitetura de Autenticação Compartilhada (Zero IAM)

Tanto o backend Node.js quanto o `.NET 10` validam **dois formatos de Bearer Token** sem exigir permissões IAM no projeto Firebase (funciona inclusive no plano Spark / Starter Tier):

1. **Firebase Auth OIDC ID Token (`RS256`)** — usado automaticamente pelo Web e pelo Flutter (`FirebaseAuth.instance.currentUser.getIdToken()`):
   - Issuer: `https://securetoken.google.com/manifest-camera-vlhpf`
   - Audience: `manifest-camera-vlhpf`
   - Chaves públicas validadas automaticamente via JWKS oficial do Google.
2. **OAuth 2.0 PKCE Access Token (`HS256`)** — usado pelo **Scalar Sandbox (`/scalar`)**:
   - Fluxo `Authorization Code + PKCE (S256)` em `/api/oauth/authorize` -> `/api/oauth/token`.
   - Exige login Google + validação da `ALLOWED_EMAILS` antes de emitir o código de uso único.

Em ambos os casos, a policy `AllowlistedInvestor` exige:
- Assinatura criptográfica válida e token não expirado;
- Claim `email_verified = true` (para tokens Firebase);
- E-mail presente na variável de ambiente `ALLOWED_EMAILS` do servidor.

---

## 5. Plano de Adoção Gradual (100% de Paridade Alcançada)

1. **Fase 1 (Concluída)**: Backend Node.js (`server.ts`) 100% protegido com OAuth 2.0 PKCE, Allowlist, CORS restrito e `/scalar` operando no AI Studio Preview.
2. **Fase 2 (Concluída — Paridade 1:1)**: Todos os endpoints de Autenticação, Mercado (`quotes`, `candles`, `search`, `catalog`, `profile`, `events`, `news`, `logo`) e IA Gemini (`status`, `analyze-asset`, `market-briefing`, `analyze-import`) estão portados em `backend-dotnet/` com os mesmos contratos JSON de `openspec/contracts/openapi.yaml`.
3. **Fase 3 (Produção Cloud Run)**: Publicar `backend-dotnet/` no Google Cloud Run via `gcloud run deploy --source .` com as variáveis de ambiente (`ALLOWED_EMAILS`, `BRAPI_TOKEN`, `GEMINI_API_KEY`, `OAUTH_JWT_SECRET`, `CORS_ALLOWED_ORIGINS`) e apontar o Flutter com `--dart-define=API_BASE_URL=https://sua-api-dotnet.run.app`.
