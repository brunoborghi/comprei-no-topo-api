# Tarefas

Três ondas, em sequência, cada uma num PR. O desenho está em [design.md](design.md). A mudança irmã é `jornada-de-ia` em `comprei-no-topo-app`: a onda 2 do app depende das ondas 1 e 2 daqui, e a onda 10 do app depende do deploy da onda 2.

**Toda onda termina com** os comandos de aceite de `docs/referencia/contratos.md` verdes (`node tools/architecture/check.cjs`, `dotnet format --verify-no-changes`, `dotnet build -c Release`, `dotnet test --filter 'Category!=Integration'`, `./tools/verify-integration.ps1`) e `openspec validate --all --strict`.

**Regra do repositório público:** testes e exemplos só com números e códigos sintéticos.

## Onda 1. Guarda, teto e teses

- [x] 1.1 Testes de aceitação, antes do código: teto por titular e total (abaixo, no limite, acima, virada do dia, chamada que falha ainda conta); tese (criar, editar com versão certa e errada, apagar, limite de 60, texto inválido, mudança de texto apaga a conferência); leitura de cartas vazia; isolamento entre duas contas em cada rota.
- [x] 1.2 `AiTextRules`, com as cinco regras de `design.md`, seção 4, e os testes de cada uma. `JourneyNote.Check` passa a usá-lo; os testes atuais da nota ficam verdes sem edição.
- [x] 1.3 Portas `IInsightStore`, `IAiBudget` e `ISharedNotes`; adaptadores `FirestoreInsightStore`, `FirestoreAiBudget` e `FirestoreSharedNotes`, com `RunContendedAsync`, a retenção de `design.md`, seção 2, e teste de integração no emulador.
- [x] 1.4 Chaves `ai.dailyPerOwner` e `ai.dailyTotal` em `SettingsCatalog`; ajustar a contagem do grupo `ia` em `SettingsCatalogTests`.
- [x] 1.5 Casos de uso `QueryAiBudget`, `ReadLetters`, `ManageTheses` e `TrackSeenFindings`; rotas `GET /budget`, `GET /letters`, `GET /theses`, `PUT` e `DELETE /theses/{ticker}`, `GET` e `PUT /findings/seen` em `InsightEndpoints.cs`; linhas em `access.csv`. Testes dos vistos: união de dois aparelhos em paralelo, limite de 200, identificador inválido descartado, isolamento entre contas, resposta com a IA desligada.
- [x] 1.6 Teto nas três rotas atuais (`analyze-asset`, `market-briefing`, `analyze-import`), no endpoint, com `reason: "daily_limit"` no `429`. Teste de que o `429` por ritmo e o `429` por teto são distinguíveis.
- [x] 1.7 Ler a cota gratuita publicada pelo provedor para os modelos de `ai.primaryModel` e `ai.fallbackModel` (requisições por minuto e por dia). Registrar os números e a data em `design.md`, seção 3, e ajustar os padrões das duas chaves para ficar abaixo da metade da cota diária. Resultado: a documentação não publica os números desses modelos; os padrões 12 e 100 foram mantidos, sem prova de que ficam abaixo da metade da cota.
- [x] 1.8 `letters`, `answers` e `compass` apagadas pelo reset, em lista separada de `ResetGroups` para não entrarem na cópia, com teste de que o reset as apaga e mantém `theses`. Conferir se existe rotina de exclusão de conta e, havendo, incluir as cinco coleções por titular. Resultado: não existe essa rotina.
- [x] 1.9 Contrato: gerar a captura, revisar, atualizar `contracts.runtime.json` e `runtime.sha256`.
- [x] 1.10 Rever o requisito "Histórico de consumo" da mudança `recargas-e-configuracao`: se ainda estiver aberta, deixar explícito no texto dela que a proibição de guardar texto da IA se refere ao histórico de consumo. Se já estiver arquivada, fazer o mesmo por delta nesta mudança.

## Onda 2. Geração

- [x] 2.1 Testes de aceitação, antes do código, com o provedor simulado, para cada uma das quatro rotas: resposta guardada não chama o modelo nem gasta o teto; geração grava e devolve; texto reprovado por cada regra devolve `502` e nada é guardado; provedor fora devolve `503` sem resposta anterior de outro contexto; teto atingido devolve `429`; IA desligada devolve `503`.
- [x] 2.2 `InsightDigest.Read`, com teste de cada descarte: tipo desconhecido, identificador malformado, assunto com caractere proibido, métrica fora da lista, número fora da faixa, nono achado.
- [x] 2.3 `WriteLetterAsync`, `ExplainAsync`, `CheckThesisAsync` e `SummarizeEarningsAsync` em `GeminiAiService.Insights.cs`, sobre `RunResilientGeminiJsonAsync`, com as chaves de contagem `letters`, `explanations`, `thesis-check` e `earnings-note`. Prompts e esquemas no código.
- [x] 2.4 `WriteLetter` e `POST /letters`: os dez passos de `design.md`, seção 5.2. Testes da semana ISO na virada do ano e à meia-noite de Brasília, da gravação concorrente e do item com `findingId` fora dos enviados.
- [x] 2.5 `ExplainAnswer` e `POST /explanations`, com o teste de revisão diferente (`409 stale_revision`).
- [x] 2.6 `CheckThesis` e `POST /theses/{ticker}/check`: referência igual sem `force` não chama o modelo; classe sem dado devolve `unknown` sem modelo; ativo fora da carteira devolve `404`; o pedido ao modelo não contém dado da carteira (teste sobre o texto do pedido simulado).
- [x] 2.7 `ReadEarningsNote` e `POST /earnings-notes/{ticker}`: teste com duas contas de que a segunda recebe a nota guardada sem chamada, e de que o pedido ao modelo não contém nada do titular.
- [x] 2.8 Casos novos em `PrivateInsightsTests` para as quatro rotas. Teste de que o log de cada rota não contém texto, número nem identificador do titular.
- [x] 2.9 `access.csv`, captura do contrato e `runtime.sha256`.
- [ ] 2.10 App, mudança de mesmo nome, tarefa 2.1: copiar o contrato e atualizar `openapi.yaml`.
- [ ] 2.11 Medição (`medicao-de-produto`, tarefa 2.3): `ai_content_generated` e `ai_content_failed` na carta da semana e no balanço em linguagem simples, que geram conteúdo para a conta. Os dois eventos entram primeiro no catálogo do app (`openspec/contracts/analytics-events.json`), e `tests/CompreiNoTopo.Tests/server-events.json` é copiado de lá. Só o tipo do conteúdo, o resultado e o tipo da falha: nenhum texto gerado, pergunta ou tese sai. Conta com a medição desligada não envia.
- [x] 2.11 Percentual no padrão brasileiro: instrução ao modelo e `AiTextRules.FormatPercents` nas quatro rotas, com teste de cada variante. Correção achada na conferência do app com dados reais.

## Onda 3. Aceite

- [ ] 3.1 Depois do deploy, com a conta do titular: escrever a carta da semana, pedir uma explicação, gravar e conferir uma tese, pedir um balanço. Conferir em `GET /api/v1/admin/usage/ai` as quatro rotas novas e os modelos usados.
- [ ] 3.2 Repetir cada pedido e conferir que a segunda resposta vem guardada e a contagem não sobe.
- [ ] 3.3 Baixar `ai.dailyPerOwner` para 1 na configuração, conferir o `429` com `daily_limit` e voltar o valor.
- [ ] 3.4 Uma semana de uso real dentro do teto e sem chamada a modelo pago. Registrar os totais, sem dado do titular.
- [ ] 3.5 Atualizar `openspec/project.md` (capacidade `investor-insights`), `README.md` e o documento de rotinas, se citarem as rotas de IA. Arquivar a mudança.
