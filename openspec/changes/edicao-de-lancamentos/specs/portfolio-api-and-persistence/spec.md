# Delta: portfolio-api-and-persistence

## ADDED Requirements

### Requirement: Correção de um lançamento em uma revisão
A API SHALL corrigir data, tipo, quantidade, preço, total, taxas e notas de um lançamento do titular em `PUT /api/v1/portfolio/transactions/{id}`, publicando a linha, a projeção e o recibo em uma única revisão, e SHALL manter o ID, a data de criação e os demais campos.

#### Scenario: Data em outro mês
- **GIVEN** uma compra registrada com a data errada
- **WHEN** o titular corrige a data para outro mês, com a revisão atual
- **THEN** o caixa muda de mês e posições e retornos são iguais aos de um livro que sempre teve a data certa
- **AND** as posições dos outros ativos não mudam

#### Scenario: Campo ausente ou não editável
- **WHEN** o corpo não traz um dos sete campos ou traz um campo desconhecido
- **THEN** a API responde 400 e não grava

#### Scenario: Sem chave ou sem revisão
- **WHEN** falta `Idempotency-Key` ou `X-Expected-Revision`
- **THEN** a API responde 428, mesmo com a exigência geral desligada

#### Scenario: Revisão vencida ou chave com outra carga
- **WHEN** a revisão esperada não é a atual ou a chave já confirmou outra carga
- **THEN** a API responde 409 `portfolio_conflict` e não grava

#### Scenario: Repetição da mesma tentativa
- **WHEN** a mesma chave chega com a mesma carga
- **THEN** a API responde 200 com o recibo original, sem nova revisão

#### Scenario: Lançamento de outra conta
- **WHEN** o ID pertence a outro titular
- **THEN** a API responde 404, como se não existisse

### Requirement: Lançamentos protegidos contra alteração manual
A API SHALL recusar com 422 a edição e a exclusão manual de lançamentos do extrato do plano, importados com `externalId` ou de uma conversão, e as que deixem o livro mais inconsistente do que estava.

#### Scenario: Linha do extrato do plano
- **WHEN** o titular edita ou exclui uma linha gravada pelo extrato do plano
- **THEN** a API responde 422 `transaction_locked` com o motivo e não grava

#### Scenario: Venda sem posição no dia
- **GIVEN** uma compra seguida de venda
- **WHEN** a alteração deixaria a venda maior do que a posição na data
- **THEN** a API responde 422 `position_oversold` e não grava

#### Scenario: Livro que já vendia a descoberto
- **WHEN** a alteração não aumenta a quantidade vendida a descoberto
- **THEN** a API grava a correção
