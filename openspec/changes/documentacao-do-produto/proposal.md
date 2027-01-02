# Proposta: Documentação do produto (parte da API)

Parte da API da mudança `documentacao-do-produto` de `comprei-no-topo-app`, onde estão as referências de mercado, as decisões do titular e o desenho (`design.md`).

## Por quê

- O `README.md` abre com a lista de endpoints e segue com configuração de WIF, segredos e rotinas. Quem chega não acha o que é a API, como roda e onde está cada assunto.
- `docs/` tem `E01.md` a `E10.md`, `E05-portas.md` e `E05-rotinas.md`: nomes de etapa, não de assunto. Vários ainda valem como regra (contratos em `E01.md`, segurança em `E02.md`, citados por `AGENTS.md`).
- Na raiz, `ARCHITECTURE_STUDY_DOTNET10.md` e `RELEASE-24.md` são históricos.
- Não há registro de decisão de arquitetura.

## O que muda

1. `docs/` reorganizado no mesmo esqueleto do app: `comecar/`, `guias/`, `referencia/`, `arquitetura/`, `decisoes/`, `historico/`.
2. `README.md` curto, na ordem do Standard Readme.
3. Arquitetura com diagramas C4 em Mermaid e os ADRs da API.
4. Verificador de links na CI.
5. A documentação da API entra no site publicado pelo app, em `desenvolvimento/api/`.

## O que não muda

- `openspec/specs/` continua sendo a regra. A documentação aponta, não copia.
- `AGENTS.md` continua com as mesmas regras; só os links mudam.
- Nenhum saldo, quantidade, extrato ou identificador do titular: o repositório e o site são públicos.
- Nenhuma rota, contrato ou comportamento muda. Por isso `skip_specs: true`.

## Impacto

- **Alterado:** `README.md`, `docs/**` (movidos), `AGENTS.md` (links), `.github/workflows/ci-pr.yml`.
- **Novo:** `docs/index.md`, `docs/comecar/**`, `docs/guias/**`, `docs/referencia/**`, `docs/arquitetura/**`, `docs/decisoes/**`, `docs/historico/**`, `tools/docs/links_check.cjs`.
- **Dependência entre repositórios:** o verificador de links e o formato vêm da onda 1 do app.

A ordem de execução está em [tasks.md](tasks.md).
