# Rotas

Para quem precisa saber que rotas a API tem e como cada grupo é protegido. Ao fim, você sabe onde está a lista e o que ela não diz.

## Onde está a lista

A lista de rotas, com parâmetros e corpos, não é repetida aqui:

- **Contrato:** [`openspec/contracts/openapi.yaml`](https://github.com/brunoborghi/comprei-no-topo-app/blob/main/openspec/contracts/openapi.yaml), no repositório do app. Como ele é conferido contra a API está em [Contratos](contratos.md).
- **API em execução:** `GET /openapi/v1.json` traz o OpenAPI 3.1 e `GET /scalar` abre o Scalar, em desenvolvimento ou com ativação explícita.
- **Quem pode chamar:** a [matriz de acesso](../../src/CompreiNoTopo.Api/Security/access.csv) classifica cada método e alias, inclusive as rotas públicas, a emissão OAuth e as três sincronizações.

As rotas ficam em `/api/v1/*`, com aliases retrocompatíveis em `/api/*`.

## Grupos

| Grupo | Proteção | Observação |
|---|---|---|
| Sistema e autenticação | `GET /api/health` e a descoberta OAuth são públicas. A emissão do código exige o token do Firebase de uma conta da lista de acesso | OAuth 2.0 com PKCE (`S256`). `GET /api/auth/me` devolve identidade, provedor e escopos |
| Mercado | `AllowlistedInvestor` | Cotações, velas, busca, catálogo, perfil, eventos, macro, Tesouro, fluxo de investidores, notícias e logos |
| Carteira | `AllowlistedInvestor`, com o titular vindo da sessão | Ver [Portas](../arquitetura/portas.md) e [Leituras da carteira](../arquitetura/leituras-da-carteira.md) |
| Inteligência artificial | `AllowlistedInvestor` | Ver [Modelos da IA](../guias/deploy.md#5-modelos-da-ia) |
| Administração e sincronizações | Administrador ou a identidade do workflow | Ver [Segurança](../arquitetura/seguranca.md) e [Operar as rotinas](../guias/rotinas.md) |

## O que o contrato não diz

- **Rotas publicadas antes da implementação.** `GET /api/market/financials/{ticker}`, `GET /api/market/fii/{ticker}`, `GET /api/market/screener` e `GET /api/v1/portfolio/exposure` respondem `404` com `reason` até as ondas de [brapi-fundamentos](../../openspec/changes/brapi-fundamentos/design.md). `GET /api/market/ownership/{ticker}`, `GET /api/market/options/{ticker}`, `GET /api/market/options/{ticker}/chain` e `POST /api/v1/admin/alerts/evaluate` fazem o mesmo até as ondas de [brapi-acompanhamento](../../openspec/changes/brapi-acompanhamento/design.md).
- **Comandos encerrados.** `GET /api/market/dumps/status` e `GET /api/v1/intelligence/dumps/status` continuam informando o estado dos arquivos históricos. Os [comandos encerrados na E03](../historico/e03.md) retornam 410 após autorização.
- **Briefing de mercado.** `POST /api/ai/market-briefing` aceita `journey`, um resumo opcional da Travessia sem valores em dinheiro, e pode devolver `journeyNote`, uma nota de até 280 caracteres. Uma nota com valor monetário ou recomendação é omitida.
- **Logos.** `GET /api/market/logo/{ticker}` é um proxy seguro de logos, com sanitizador de SVG e cache de 24 horas.
- **Fontes.** De onde vem cada dado de mercado está em [Fontes de mercado](../arquitetura/fontes-de-mercado.md).

Conferido em 2027-01-02.
