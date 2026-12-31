# Validação: Pendências da carteira (API)

Contagens lidas em 30/12/2026 na tela de Pendências do app em produção, com a sessão do titular. Só quantidades.

- **Onda 1:** relatório calculado às 16:54, com a API anterior à Onda 2.
- **Onda 2:** relatório calculado às 17:04, com a Onda 2 publicada às 16:55.

| Medida | Antes | Onda 1 | Onda 2 | Alvo da Onda 2 | Resultado |
|---|---|---|---|---|---|
| Direitos sem data de pagamento ou em revisão | 61 | 11 | 11 | só data ex nos últimos 90 dias | Não atingido: 9 são mais antigos |
| Pagamentos do arquivo sem par no livro, desde 07/2024 | 65 | 7 | 8 | menos de 5 | Não atingido |
| Meses com "preços históricos incompletos" | 76 | 58 | 58 | só meses com pregão sem preço | Atingido pela regra; a lista não diminuiu |
| Meses com "diferenças nos proventos" | 75 | 66 | 41 | menos de 10 | Não atingido |
| Grupos automáticos que são só o dia corrente | 3 | 0 | 0 | 0 | Atingido |
| Ações da B3 sem evento do brapi | 6 | não medido | não medido | 0 | O app não mostra |
| Chamadas ao brapi por dia | acima da cota | não medido | não medido | uma por ativo em carteira | O app não mostra |

A tela junta em "sem data de pagamento" e "em revisão" os estados `missing_payment` e `review`. A primeira linha pode contar mais do que `missing_payment`.

## Comparação de proventos, período inteiro

| | Onda 1 | Onda 2 |
|---|---|---|
| Valores diferentes | 113 | 26 |
| Só no arquivo | 36 | 37 |
| Só na carteira | 11 | 12 |

A tolerância resolveu 87 das 113 diferenças de valor. Quase não mudou o que existe só de um lado. Dos 41 meses, 11 são de 07/2024 em diante.

## Regras da Onda 2 em um mês fechado (02/2026)

| Código | Onda 1 | Onda 2 |
|---|---|---|
| `rdb_gross_cdi` | 84 | 3 |
| `carried_price` | 304 | 8 |
| `known_payments_only` | 1 | 19 |

O retorno dos nove meses conferidos, de 01 a 09/2026, é o mesmo nas duas leituras.

`known_payments_only` agora conta ativos: 19 em 02/2026 e 20 em 12/2026. A causa não aparece na tela. A hipótese é o conjunto `IncomeUnavailable`, que mantém todo ativo completado pelo arquivo de proventos (D2.4). Enquanto for assim, esses meses não chegam a `verified`.

## Pendente

- Medir as duas linhas do brapi, que dependem de leitura no servidor.
- Identificar os 8 pagamentos do arquivo sem par desde 07/2024 e as 26 diferenças de valor. O app não diz qual pagamento diverge.
- Causa de `known_payments_only`: confirmada em teste com dados sintéticos em 31/12/2026. Todo ativo presente no arquivo de proventos era marcado em todos os meses, mesmo quando o arquivo concordava com a fonte. Corrigida na tarefa 2.7. Falta contar de novo depois de publicada, para saber quantos ativos vinham daí.
- Os 9 direitos antigos sem data: não há evidência nem pagamento no arquivo que os resolva.
