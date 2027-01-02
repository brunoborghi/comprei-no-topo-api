# Rotinas agendadas

Para quem quer saber o que roda sozinho, quando e com que efeito. Ao fim, você localiza o workflow de cada rotina.

Todas são workflows do GitHub Actions em [`.github/workflows/`](../../.github/workflows). A API não tem agendador próprio. Como ligar, desligar e conferir as coletas está em [Operar as rotinas](../guias/rotinas.md). O horário é o de Brasília, e o GitHub pode atrasar alguns minutos.

## Coletas

Chamam uma rota de tarefa no executor, com identidade OIDC do próprio workflow.

| Workflow | Quando | O que faz |
|---|---|---|
| `sync-official-market-data.yml` | 21h, de segunda a sexta | Fechamentos da B3, proventos, séries do Banco Central e demais séries oficiais |
| `sync-investor-flow.yml` | 21h35, de segunda a sexta; 7h35, de terça a sábado; depois de cada deploy | Fluxo de investidores do boletim da B3 |
| `sync-portfolio-fundamentals.yml` | A cada 6 horas, aos 23 minutos (21h23, 3h23, 9h23 e 15h23) | Indicadores das posições dos titulares configurados |
| `evaluate-alerts.yml` | **Agenda desligada.** Só à mão | Avalia os alertas ativos e grava e envia os avisos |

A agenda dos alertas espera os pré-requisitos da onda 3 de [brapi-acompanhamento](../../openspec/changes/brapi-acompanhamento/design.md).

## Qualidade e segurança

Não tocam na API publicada.

| Workflow | Quando | O que faz |
|---|---|---|
| `coverage.yml` | 3h17, todo dia | Relatório de cobertura da `main`, no artefato `api-coverage-<sha>` |
| `codeql.yml` | 4h11, às segundas | Análise de segurança do código. O resultado vai para a aba Security |
| `scorecard.yml` | 4h41, às segundas | Avaliação de práticas do repositório. O resultado vai para a aba Security |
| Dependabot (`.github/dependabot.yml`) | 6h, às segundas | Abre PRs de atualização de pacotes .NET, das dependências dos testes de regras e das Actions |

## Sem agenda

| Workflow | O que dispara | O que faz |
|---|---|---|
| `ci-pr.yml` | Cada PR para a `main`. O deploy também o chama quando não há verificação a reaproveitar | Verificadores, build, testes e integrações |
| `deploy-cloudrun.yml` | Push na `main` ou à mão | Publica a API. Ver [Publicar no Cloud Run](../guias/deploy.md) |

Todos os workflows agendados aceitam também disparo manual, menos o Dependabot, que se aciona pela aba Insights do GitHub.

Conferido em 2027-01-02.
