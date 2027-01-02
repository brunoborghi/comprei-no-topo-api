# OpenSpec da API

Esta pasta descreve o que a API .NET 10 (`comprei-no-topo-api`) cumpre. O app tem a própria pasta `openspec/`, em `comprei-no-topo-app`.

## Um OpenSpec por repositório

- **O requisito mora em quem o cumpre.** Cálculo, persistência, rota, coleta e regra do banco são da API. Tela, texto, estado local, envio e tratamento da resposta são do app. O outro lado cita, não copia.
- **Entrega nos dois repositórios:** uma mudança em cada um, com o mesmo nome. Cada `tasks.md` tem só as tarefas do próprio repositório e diz de qual tarefa do outro depende. Cada uma é arquivada quando a sua parte termina.
- **Contratos têm um lugar só, no app:** `openapi.yaml` e `firestore-contract.json` ficam em `openspec/contracts/` de `comprei-no-topo-app`, onde o verificador os compara com `tests/CompreiNoTopo.Tests/contracts.runtime.json`. Uma mudança daqui que altera o contrato inclui a tarefa de atualizá-los.
- **O arquivo anterior a 29/12/2026 está no app,** em `openspec/changes/archive/`, inclusive o das entregas da API. As próximas mudanças da API são arquivadas aqui.

## Pastas

- `specs/<capacidade>/spec.md`: o comportamento em vigor. Requisito com `MUST` ou `SHALL` e cenários `#### Scenario:`.
- `changes/<nome>/`: `proposal.md`, `design.md` (opcional), `tasks.md` e o delta em `specs/<capacidade>/spec.md`. Mudança só de conferência leva `skip_specs: true` em `.openspec.yaml`.
- `changes/archive/<data>-<nome>/`: mudanças encerradas.

## Especificações

| Capacidade | Escopo |
|---|---|
| `portfolio-api-and-persistence` | Livro, importação, reset, saldo, proventos, retornos, risco, metas e acesso |
| `dados-de-mercado-public-and-dumps` | Séries oficiais, identidade dos instrumentos, notícias, calendário e históricos |
| `market-data-pipeline` | Coleta e revisão de documentos de Fundos.NET, CVM e RI |
| `dividend-coverage`, `domestic-reconciliation`, `international-income` | Prova de cobertura e ligação dos proventos |
| `financial-acceptance` | Condições para publicar números financeiros |
| `tax-report` | Apuração fiscal por exercício |
| `ai-orchestration` | Modelos, fallback e isolamento das respostas de IA |
| `repo-governance-and-cicd` | CI, deploy no Cloud Run e liberação |

## Regras de escrita

O repositório é público. Nenhum saldo, quantidade, extrato ou identificador do titular entra em especificação, mudança, teste ou PR. Exemplos usam números e códigos sintéticos.

Mudança que cria rotina ou gera conteúdo para a conta declara o evento de servidor dela. O evento é definido primeiro no catálogo do app (`openspec/contracts/analytics-events.json`), e `tests/CompreiNoTopo.Tests/server-events.json` é a cópia conferida por teste.

Conferência: `openspec validate --all --strict`.
