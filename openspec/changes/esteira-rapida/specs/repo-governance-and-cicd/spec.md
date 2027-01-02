## ADDED Requirements

### Requirement: Integração sem exigir ramo atualizado
O ruleset `protect-main` MUST exigir o check `CI (.NET 10 Build & Test)` aprovado e MUST NOT exigir que o ramo do Pull Request contenha a ponta da `main`. A esteira de deploy MUST executar a verificação completa antes de implantar todo merge cujo conteúdo não seja idêntico ao verificado no Pull Request.

#### Scenario: Pull Request aprovado atrás da main
- **GIVEN** um Pull Request com a CI aprovada e o ramo atrás da `main`
- **WHEN** o merge é solicitado
- **THEN** o GitHub aceita o merge sem pedir atualização do ramo

#### Scenario: Main quebrada
- **GIVEN** um merge em `main` cuja verificação completa falha
- **WHEN** a esteira de deploy termina
- **THEN** o deploy não é iniciado e existe uma issue aberta com o rótulo `main-quebrada`, o SHA e o link da execução

#### Scenario: Main recuperada
- **GIVEN** uma issue `main-quebrada` aberta
- **WHEN** a verificação de um merge posterior é aprovada
- **THEN** a issue é fechada

### Requirement: CI seletiva por caminho
A CI de Pull Request MUST executar a compilação, os testes de unidade e as integrações com emulador só quando algum arquivo alterado estiver fora da lista de documentação. Na falha ao determinar os arquivos alterados, a CI MUST executar tudo. O check obrigatório MUST falhar quando um job necessário for pulado.

#### Scenario: Pull Request só de documentação
- **GIVEN** um Pull Request que altera só arquivos de `docs/` e `openspec/`
- **WHEN** a CI é executada
- **THEN** só os verificadores Node e Python rodam e o check obrigatório é aprovado

#### Scenario: Documentação e código no mesmo Pull Request
- **GIVEN** um Pull Request que altera `docs/` e um arquivo de `src/`
- **WHEN** a CI é executada
- **THEN** a suíte de unidade e as quatro integrações rodam

#### Scenario: Job necessário pulado
- **GIVEN** um Pull Request com código alterado
- **WHEN** um job de integração termina como pulado
- **THEN** o check obrigatório falha

#### Scenario: Verificação da main
- **GIVEN** a esteira de deploy chamando a CI
- **WHEN** a CI é executada
- **THEN** todos os jobs rodam, sem seleção por caminho

### Requirement: Cobertura fora do Pull Request
A cobertura de código MUST ser coletada por um workflow diário, em binários instrumentados, e MUST NOT repetir a suíte de unidade dentro da CI de Pull Request.

#### Scenario: CI de Pull Request
- **GIVEN** um Pull Request com código alterado
- **WHEN** a CI é executada
- **THEN** a suíte de unidade roda uma vez, em binários sem instrumentação

#### Scenario: Coleta diária
- **GIVEN** o workflow de cobertura agendado
- **WHEN** ele termina
- **THEN** o artefato traz um `coverage.cobertura.xml` não vazio
