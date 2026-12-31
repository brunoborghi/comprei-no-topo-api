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

## Contagem depois da tarefa 2.7

Relatório calculado em 31/12/2026 às 08:54, com a correção publicada às 08:04 (horário de Brasília).

| Mês de 2026 | `known_payments_only` antes | Depois |
|---|---|---|
| 02 | 19 | 0 |
| 12 | 20 | 2 |

Nos 11 meses conferidos, de 02 a 12/2026, o código ficou em zero em 02, 03, 04, 05, 06, 08 e 11, em um ativo em 07, 09 e 10, e em dois em 12. O retorno de 01 a 09/2026 é o mesmo de antes.

Nenhum desses meses chegou a `verified`. Todos trazem `investidor10_payments` e `rdb_gross_cdi`, e mais um código que o app mostra como "Outros dados do cálculo". Pelo código, o mais provável é `monthly_quote`, que o app não traduz.

"Diferenças nos proventos" passou de 41 para 39 meses. A tarefa 2.7 não mexe nessa comparação, e a causa não foi investigada. As outras linhas da primeira tabela que a tela mostra não mudaram: 11 direitos sem data ou em revisão e 58 meses com preços incompletos.

## Contagem depois da tarefa 2.8

Relatório calculado em 31/12/2026 às 09:28, com a mudança publicada às 09:19 (horário de Brasília). Foram abertos os 12 meses de 2026.

| Código | Antes, de 02 a 12 | Depois, de 01 a 12 |
|---|---|---|
| `investidor10_payments` | todos os meses | 03, 08 e 10 com 1; 11 com 3 |
| `monthly_quote` ("Outros dados do cálculo") | todos os meses | só 12, mês sem cota de fechamento |
| `rdb_gross_cdi` | todos os meses | todos os meses, com a mesma quantidade: 3 de 01 a 05, 5 de 06 a 12 |

O aviso do arquivo aparece só nos meses com diferença na comparação, e o número é a soma das diferenças. "Outros dados do cálculo" sumiu onde há cota de fechamento, o que confirma que era `monthly_quote`.

Nenhum RDB saiu da contagem. Nenhum deles tem, então, saldo do extrato nos dois fins de mês em 2026.

Os retornos de 01 a 09 foram comparados na contagem anterior e não mudaram. Os de 10 a 12 não foram comparados. A regra da 2.8 não altera o cálculo do retorno. Nenhum mês chegou a `verified`. Em 01 e 02 restam dois motivos: `rdb_gross_cdi` e oito cotações carregadas.

## Pendente

- Medir as duas linhas do brapi, que dependem de leitura no servidor.
- Identificar os 8 pagamentos do arquivo sem par desde 07/2024 e as 26 diferenças de valor. O app não diz qual pagamento diverge.
- Causa de `known_payments_only`: confirmada em teste com dados sintéticos em 31/12/2026. Todo ativo presente no arquivo de proventos era marcado em todos os meses, mesmo quando o arquivo concordava com a fonte. Corrigida na tarefa 2.7 e contada de novo em 31/12/2026, acima.
- Causa dos ativos que ainda trazem `known_payments_only` em 07, 09, 10 e 12/2026. A tela não diz quais são.
- Extratos de fechamento dos RDBs: sem o saldo do fim de cada mês, `rdb_gross_cdi` continua em todos eles.
- Os 9 direitos antigos sem data: não há evidência nem pagamento no arquivo que os resolva.
