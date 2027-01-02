# Tarefas

Três ondas. O desenho está em `openspec/changes/documentacao-do-produto/design.md` de `comprei-no-topo-app`; as seções citadas são de lá.

**Antes de começar:** `git fetch` e conferir a distância até `origin/main`.

**Toda onda termina com** `node tools/docs/links_check.cjs` verde.

**Regra de todas as ondas:** as regras de escrita da seção 3 do desenho. Exemplos com números e códigos sintéticos.

## Onda 1. Esqueleto e README (sozinha)

- **Arquivos:** `docs/**` (movidos), `docs/index.md`, `README.md`, `AGENTS.md` (links), `ARCHITECTURE_STUDY_DOTNET10.md`, `RELEASE-24.md`, `tools/docs/links_check.cjs` e o teste, `.github/workflows/ci-pr.yml`.
- **Depende de:** onda 1 do app (verificador de links e registro `0000-como-documentamos.md`).

- [ ] 1.1 Ler cada arquivo de `docs/` e da raiz e classificar: regra em vigor, explicação em vigor ou histórico. Anotar a classificação no PR.
- [ ] 1.2 Mover com `git mv`:
  - o que é regra ou explicação em vigor vai para `arquitetura/` ou `referencia/` com nome de assunto (`E01.md` para `referencia/contratos.md`, `E02.md` para `arquitetura/seguranca.md`, `E05-portas.md` para `arquitetura/portas.md`, `E05-rotinas.md` para `arquitetura/rotinas.md`; os demais conforme a 1.1);
  - `ARCHITECTURE_STUDY_DOTNET10.md`, `RELEASE-24.md` e os documentos de etapa encerrada vão para `historico/`.
- [ ] 1.3 Corrigir quem cita os caminhos antigos: `AGENTS.md`, `openspec/`, `tests/` (há testes que leem arquivos de liberação, como `TestReleaseFiles.cs`), `tools/` e os workflows. Rodar a suíte de unidade: nenhum teste pode depender de um caminho antigo.
- [ ] 1.4 Copiar `links_check.cjs` e o teste do app para `tools/docs/` e acrescentar ao passo dos verificadores Node de `ci-pr.yml`. Se a onda 2 de `esteira-rapida` estiver aberta, esperar o merge dela.
- [ ] 1.5 `README.md` novo, em até 120 linhas: o que é a API, diagrama de contexto, como rodar, como validar, mapa da documentação, como entregar. A lista de endpoints sai: o README aponta para o Scalar e para `openspec/contracts/openapi.yaml` do app. O conteúdo de WIF, segredos, variáveis e rotinas vai para `guias/`, sem perder nenhuma instrução.
- [ ] 1.6 `docs/index.md`.

## Onda 2. Conteúdo (em paralelo com as ondas 2 a 5 do app; aqui, até três sessões, uma por pasta)

- **Depende de:** onda 1.

### 2A. Arquitetura e decisões (`docs/arquitetura/**`, `docs/decisoes/**`)

- [ ] 2.1 `visao-geral.md`: diagrama C4 de contêineres visto da API (Cloud Run, Firestore, Secret Manager, rotinas do GitHub Actions, fontes de mercado, Gemini, GA4).
- [ ] 2.2 `camadas.md`: Domain, Application, Infrastructure e Api, o que cada uma pode referenciar e qual teste de fronteira garante (`DomainBoundaryTests`, `EndpointBoundaryTests`, `ReleaseBoundaryTests`, `tools/architecture/check.cjs`).
- [ ] 2.3 `dados.md`: coleções, quem lê e quem grava, escrita com revisão e recibo. Aponta para `firestore-contract.json` do app e para a matriz de acesso, sem copiar.
- [ ] 2.4 `fontes-de-mercado.md`: cada fonte, o que vem dela, a ordem de preferência e o que acontece quando falha.
- [ ] 2.5 ADRs da API: os pares dos ADRs 2, 3, 4 e 6 do app, com o mesmo número, e os próprios: escrita atômica com revisão e recibo; WIF sem chave estática; identidade de execução separada da de deploy; IA com fallback e sem análise falsa. Cada um cita o documento ou a mudança de onde a decisão veio.

### 2B. Começar e guias (`docs/comecar/**`, `docs/guias/**`)

- [ ] 2.6 `comecar/primeiro-dia.md`: do clone ao primeiro PR verde, com emulador. Executar cada passo numa cópia limpa.
- [ ] 2.7 Guias: `rodar.md`, `testar.md` (unidade e integração com emulador), `entregar.md`, `novo-endpoint.md` (endpoint, caso de uso, porta, adaptador, como em `AGENTS.md`), `nova-fonte-de-dados.md`, `deploy.md` (WIF, segredos, variáveis), `rotinas.md`.

### 2C. Referência (`docs/referencia/**`)

- [ ] 2.8 `variaveis-e-segredos.md` (só os nomes e para que servem), `rotinas-agendadas.md` (uma por workflow), `verificadores.md`, `matriz-de-acesso.md` (aponta para `access.csv`).
- [ ] 2.9 Conferir contra `.github/workflows/` e `tools/`: nenhuma variável, rotina ou verificador fora das listas.

## Onda 3. Fecho

- **Depende de:** onda 2.

- [ ] 3.1 `docs/index.md` com todas as páginas. Entregar a lista ao fecho do app (tarefa 6.1 de lá), que põe na navegação do site.
- [ ] 3.2 Conferir no site publicado a seção `desenvolvimento/api/`.
- [ ] 3.3 `openspec validate --all --strict` e arquivar.
