# repo-governance-and-cicd Specification

## Purpose
Define as responsabilidades do repositório `comprei-no-topo-api`, a integração contínua, o deploy no Cloud Run e as condições de liberação.

## Requirements

### Requirement: Segregação de responsabilidades entre repositórios
O ecossistema Comprei no Topo MUST manter o backend `.NET 10` exclusivamente na raiz do repositório `comprei-no-topo-api`, remover `backend-dotnet/` do repositório `comprei-no-topo-web` e preservar `comprei-no-topo-app` como cliente Flutter multiplataforma independente.

#### Scenario: Repositório API isolado e compilável
- **GIVEN** o conteúdo migrado de `backend-dotnet/` na raiz de `comprei-no-topo-api`
- **WHEN** o build `.NET 10` é executado na raiz de `comprei-no-topo-api`
- **THEN** o projeto compila e publica sem depender de arquivos de `comprei-no-topo-web`

#### Scenario: Protótipo Web sem backend .NET duplicado
- **GIVEN** o repositório `comprei-no-topo-web` após a limpeza
- **WHEN** sua árvore de diretórios é inspecionada
- **THEN** o diretório `backend-dotnet/` não existe e o protótipo conceitual permanece funcional de forma independente

### Requirement: Deploy automático da API .NET 10 no Google Cloud Run via WIF
A esteira de CI/CD de `comprei-no-topo-api` MUST autenticar no projeto GCP `comprei-no-topo-api` exclusivamente via Workload Identity Federation (sem chaves JSON estáticas), validar o build `.NET 10` e implantar o serviço no Cloud Run (`us-west2`) preservando segredos no Secret Manager e o contrato de `openspec/contracts/openapi.yaml` do app.

#### Scenario: Deploy disparado por push na branch main
- **GIVEN** um commit integrado na branch `main` de `comprei-no-topo-api` com credenciais WIF configuradas
- **WHEN** o workflow de deploy é executado
- **THEN** o build `.NET 10` é validado, o deploy no Cloud Run `us-west2` conclui com sucesso e `GET /api/health` responde `200 OK`

#### Scenario: Bloqueio de deploy em falha de build
- **GIVEN** um commit em `comprei-no-topo-api` com erro de compilação ou teste
- **WHEN** o workflow de CI/CD é executado
- **THEN** a etapa de build falha e o deploy no Cloud Run não é iniciado

#### Scenario: Política CORS e segredos preservados no Cloud Run
- **GIVEN** a aplicação Flutter Web hospedada no Render e os segredos gerenciados no Secret Manager
- **WHEN** o deploy do serviço Cloud Run é concluído
- **THEN** `CORS_ALLOWED_ORIGINS` autoriza a origem HTTPS do Render sem wildcard `*`, `FIREBASE_PROJECT_ID` permanece `manifest-camera-vlhpf` e nenhum segredo é gravado em código ou logs

### Requirement: Validação automática de CI em Pull Requests para main
O repositório `comprei-no-topo-api` MUST executar um workflow dedicado de CI em eventos `pull_request` direcionados à branch `main`, sem disparar deploys de produção durante a validação do PR.

#### Scenario: Pull Request válido na API .NET 10
- **GIVEN** um Pull Request aberto contra `main` em `comprei-no-topo-api`
- **WHEN** o workflow `ci-pr.yml` é executado
- **THEN** `dotnet restore`, `dotnet build -c Release` e `dotnet test` (quando houver projetos de teste) são executados e reportam status check verde sem acionar deploy no Cloud Run

#### Scenario: Bloqueio de merge em falha de CI no Pull Request
- **GIVEN** um Pull Request com erro de compilação, análise estática ou teste falhando
- **WHEN** o workflow `ci-pr.yml` conclui com erro
- **THEN** o status check obrigatório falha e o GitHub bloqueia o merge na branch `main`

#### Scenario: Deploy de código já verificado no Pull Request
- **GIVEN** um merge em `main` com conteúdo idêntico ao do Pull Request, cuja última CI terminou com sucesso
- **WHEN** a esteira de deploy é executada
- **THEN** a verificação não é repetida e o deploy prossegue

#### Scenario: Deploy sem verificação comprovada
- **GIVEN** um commit com conteúdo diferente do Pull Request, sem CI aprovada ou cuja consulta falhou
- **WHEN** a esteira de deploy é executada
- **THEN** a verificação completa é executada e o deploy só prossegue se ela for aprovada

### Requirement: Proteção da branch main via GitHub Rulesets
A branch `main` do repositório `comprei-no-topo-api` MUST ser protegida por um GitHub Ruleset que bloqueia `force-push`, bloqueia exclusão da branch e exige integração via Pull Request com status check de CI aprovado.

#### Scenario: Tentativa de force-push ou exclusão da branch main
- **GIVEN** o Ruleset ativo na branch `main`
- **WHEN** ocorre uma tentativa de `git push --force` ou exclusão da branch `main`
- **THEN** o GitHub rejeita a operação preservando o histórico linear e íntegro da branch

#### Scenario: Merge de Pull Request em fluxo de desenvolvedor solo
- **GIVEN** um Pull Request aberto em uma branch de trabalho (`feat/*`, `fix/*`, `refactor/*` ou `chore/*`) contra `main` com o status check de CI verde
- **WHEN** o mantenedor realiza o merge do Pull Request
- **THEN** o merge é permitido sem exigir aprovação de um segundo revisor e dispara normalmente a esteira de CD de `main`

### Requirement: Reconciliação integrada, custo e liberação
A liberação SHALL exigir evidência de reconciliação, isolamento, custo e reversão por domínio e manter explícitos os impedimentos externos.

#### Scenario: A versão candidata diverge do oráculo, vaza dado privado ou requer despesa nova
- **WHEN** a versão candidata diverge do oráculo, vaza dado privado ou requer despesa nova
- **THEN** o domínio afetado não é liberado e há versão anterior ou modo seguro para recuperação

#### Scenario: Uma dependência externa ou validação fiscal não está disponível
- **WHEN** uma dependência externa ou validação fiscal não está disponível
- **THEN** o relatório distingue impedido, executado e aprovado por plataforma e produto, sem fechar o item por suposição

#### Scenario: Retorno ao contrato anterior
- **WHEN** uma geração de projeção falha após registrar uma tentativa confirmada
- **THEN** a reversão preserva a operação, mantém o acesso ao recibo e impede confirmação duplicada

### Requirement: Medição comparável e proteção contra promoção insegura
A candidata SHALL ter integridade, custo, desempenho e reversão avaliados com as mesmas massas e critérios predefinidos.

#### Scenario: Comparação de recuperação e consumo
- **WHEN** uma nova implementação é comparada com a recuperação segmentada da 23
- **THEN** a evidência separa tempo por fase, indisponibilidade, alocações, pico de memória e operações de armazenamento, discriminando medição e estimativa

#### Scenario: Divergência ou falha de reversão
- **WHEN** existe divergência fora da tolerância, exposição privada, nova despesa sem aprovação ou recuperação não demonstrada
- **THEN** a promoção fica bloqueada e o modo seguro mantém os recibos e as transferências admitidas
