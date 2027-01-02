# Proposta: Revisão geral (parte da API)

Parte da API da mudança `revisao-geral` de `comprei-no-topo-app`, onde estão o método, o formato do achado, a régua de gravidade, as decisões do titular e o desenho (`design.md`).

## Por quê

Foram 164 PRs em 14 dias neste repositório, cada um revisto pela própria entrega. A `main` tem 291 arquivos em `src/` e 210 em `tests/`. Ninguém olhou o conjunto.

O que já existe e fica: os testes de fronteira (`DomainBoundaryTests`, `EndpointBoundaryTests`, `ReleaseBoundaryTests`), `tools/architecture/check.cjs`, a matriz de acesso (`access.csv`), o documento de segurança `docs/arquitetura/seguranca.md` e as integrações com emulador. A revisão confere se continuam dizendo a verdade e olha o que eles não cobrem.

O que falta, conferido em 02/01/2027: alertas do Dependabot desligados, sem CodeQL, sem Scorecard; a varredura de segredos do GitHub está ligada, mas só cobre padrões de provedores conhecidos; actions fixadas por tag; o repositório é público e ninguém levantou o que isso expõe.

## O que muda

1. Insumos automáticos (onda 0).
2. Auditoria em três frentes, só de leitura: **B1** arquitetura e código .NET, **B2** segurança da API, **B3** dados e infraestrutura. A frente **C1** (cadeia de entrega e exposição pública) cobre os dois repositórios e roda a partir do app.
3. Correção de todos os achados, em PRs pequenos por projeto.
4. Verificador para o que puder voltar.

## O que não muda

- Nenhuma rota, contrato ou regra do banco muda por esta proposta. Correção que mude um deles abre mudança própria, com delta. Por isso `skip_specs: true`.
- Achado de segurança em aberto não entra no git.
- As entregas de funcionalidade continuam em paralelo.

## Impacto

- **Configuração do GitHub (titular autoriza):** alertas do Dependabot e relato privado de vulnerabilidade (tarefa 0.7 do app, nos dois repositórios).
- **Novo:** `docs/revisao/2027-01/**`, `.github/dependabot.yml`, `.github/workflows/codeql.yml`, `.github/workflows/scorecard.yml`.
- **Alterado:** `.gitignore`, `Directory.Build.props` (ou os `.csproj`), `.github/workflows/*.yml` (actions por hash), e o código que cada achado pedir.

A ordem de execução está em [tasks.md](tasks.md).
