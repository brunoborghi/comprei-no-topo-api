# tax-report Specification

## Purpose
Define a apuração fiscal por exercício feita pela API, com regras homologadas, memória das parcelas e pendências explícitas.

## Requirements

### Requirement: Apuração por exercício e conciliação com informes
O relatório por exercício SHALL reconciliar operações, créditos, custos e informes por produto e instituição, mantendo incertezas fora de resultados conclusivos.

#### Scenario: O exercício possui duas instituições, operações no mesmo dia e posição encerrada antes de dezembro
- **WHEN** o exercício possui duas instituições, operações no mesmo dia e posição encerrada antes de dezembro
- **THEN** a memória explica cada parcela e conserva os documentos de origem e as regras vigentes sem inferir a partir da posição atual

#### Scenario: Faltam histórico, classificação ou regra homologada
- **WHEN** faltam histórico, classificação ou regra homologada
- **THEN** o item fica pendente com motivo e não contamina o imposto de outro regime nem indica valor pagável indevido

#### Scenario: Fechamento após venda posterior
- **WHEN** um título presente em 31 de dezembro é vendido no exercício seguinte
- **THEN** a posição histórica não desaparece do exercício anterior e sua base é reconciliada com o informe

### Requirement: Matriz fiscal e contenção de resultados indevidos
O cálculo fiscal SHALL distinguir produto sem regra, dado incompleto e zero confirmado, preservando as salvaguardas de renda fixa no relatório.

#### Scenario: Uma carteira contém apenas produtos de renda fixa e Tesouro dos casos de homologação
- **WHEN** uma carteira contém apenas produtos de renda fixa e Tesouro dos casos de homologação
- **THEN** o fluxo mensal de renda variável não cria DARF nem pendência desses produtos

#### Scenario: Ausência de regra aprovada
- **WHEN** o exercício escolhido não possui regra homologada para a combinação de classe e modalidade
- **THEN** o relatório sinaliza revisão necessária sem concluir saldo devido, quitação ou isenção
