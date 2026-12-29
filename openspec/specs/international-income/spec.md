# international-income Specification

## Purpose

Define os dados que um provento do exterior precisa trazer, com moeda, retenção, taxas e câmbio identificados por fonte.

## Requirements

### Requirement: Proventos internacionais
Cada evento SHALL distinguir data ex, registro, pagamento, moeda, retenção, taxas e câmbio com fonte.

#### Scenario: O emissor confirma apenas o valor unitário
- **WHEN** O emissor confirma apenas o valor unitário
- **THEN** a conferência em reais permanece pendente

#### Scenario: A custódia informa câmbio e taxas
- **WHEN** A custódia informa câmbio e taxas
- **THEN** a memória registra conversão e retenção sem duplicar créditos
