# Comprei no Topo · API

> A API do Comprei no Topo: guarda a carteira de cada titular, calcula os números e é a única porta do app para dados de mercado e para a IA.

[![CI](https://github.com/brunoborghi/comprei-no-topo-api/actions/workflows/ci-pr.yml/badge.svg)](https://github.com/brunoborghi/comprei-no-topo-api/actions/workflows/ci-pr.yml)
[![Deploy da API](https://github.com/brunoborghi/comprei-no-topo-api/actions/workflows/deploy-cloudrun.yml/badge.svg?branch=main)](https://github.com/brunoborghi/comprei-no-topo-api/actions/workflows/deploy-cloudrun.yml)

## O que é

API em .NET 10 (ASP.NET Core Minimal APIs) para o [app Flutter](https://github.com/brunoborghi/comprei-no-topo-app) em Web, Android e iOS. Ela roda no Google Cloud Run, no projeto `comprei-no-topo-api`, região `us-west2`. O login é pelo Google, com Firebase Auth, e só entra quem está na lista de acesso. A carteira fica no Firestore. Cotações, proventos, indicadores e notícias vêm de fontes de mercado, e a IA é o Gemini, sempre chamado pelo servidor.

```mermaid
flowchart LR
    pessoa([Pessoa que investe]) --> app[App Flutter<br/>Web, Android e iOS]
    app -- "HTTPS + token do Firebase" --> api[API .NET 10<br/>Cloud Run]
    app -. login .-> auth[Firebase Auth]
    api --> auth
    api --> banco[(Firestore)]
    api --> segredos[Secret Manager]
    api --> mercado[Fontes de mercado<br/>BRAPI, Yahoo, B3, BCB,<br/>Tesouro, CVM e SEC]
    api --> ia[Gemini]
    rotinas[Rotinas do GitHub Actions] -- OIDC --> api
```

O código tem quatro projetos, com as regras em [AGENTS.md](AGENTS.md):

- `src/CompreiNoTopo.Domain`: regras financeiras puras.
- `src/CompreiNoTopo.Application`: casos de uso e portas.
- `src/CompreiNoTopo.Infrastructure`: Firestore, fontes externas, IA e rotinas.
- `src/CompreiNoTopo.Api`: composição e rotas em `/api/v1/*`, com os aliases `/api/*`.

A lista de rotas não fica aqui. Ela está no Scalar da API em execução (`/scalar`) e em [`openspec/contracts/openapi.yaml`](https://github.com/brunoborghi/comprei-no-topo-app/blob/main/openspec/contracts/openapi.yaml), no repositório do app.

## Como rodar

Você precisa do [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) na versão de `global.json` e de um projeto Firebase.

```bash
export ALLOWED_EMAILS="<seu-email>"
export FIREBASE_PROJECT_ID="<projeto-firebase>"
export FIREBASE_WEB_API_KEY="<web-api-key-publica-do-firebase>"
export FIREBASE_APP_ID="<app-id-do-firebase>"
dotnet run --project src/CompreiNoTopo.Api
```

O Scalar abre em `http://localhost:5080/scalar`. As variáveis opcionais e os detalhes estão em [Rodar a API localmente](docs/guias/rodar.md).

## Como validar

Antes de qualquer push:

```bash
node tools/architecture/check.cjs
node tools/docs/links_check.cjs
dotnet restore CompreiNoTopo.sln
dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore
dotnet build CompreiNoTopo.sln -c Release --no-restore
dotnet test CompreiNoTopo.sln -c Release --no-build --filter 'Category!=Integration'
```

As integrações com o emulador do Firestore e os demais verificadores estão em [Testar a API](docs/guias/testar.md).

## Documentação

A porta de entrada é [docs/index.md](docs/index.md). Um caminho por leitor:

| Você é | Comece por |
|---|---|
| Dev que chega | [Rodar](docs/guias/rodar.md), [testar](docs/guias/testar.md) e [entregar](docs/guias/entregar.md) |
| Quem opera | [Publicar no Cloud Run](docs/guias/deploy.md) e [operar as rotinas](docs/guias/rotinas.md) |
| Quem consulta | [Contratos](docs/referencia/contratos.md), [rotas](docs/referencia/rotas.md) e [fontes de mercado](docs/arquitetura/fontes-de-mercado.md) |
| Titular e agentes | [AGENTS.md](AGENTS.md), [openspec/](openspec/project.md) e [segurança](docs/arquitetura/seguranca.md) |

A mesma documentação entra no site do produto, montado pelo repositório do app, na seção de desenvolvimento.

## Como entregar

Toda mudança entra por pull request, com a CI verde. O caminho e o que a CI roda estão em [Entregar uma mudança](docs/guias/entregar.md). Requisitos moram em `openspec/specs/`, e os contratos em `openspec/contracts/` do app: mude a especificação antes do código.

## Licença

Todos os direitos reservados. O repositório é público para leitura; não há licença de uso, cópia ou distribuição.
