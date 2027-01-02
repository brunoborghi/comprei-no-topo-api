# Portas: autoridade da carteira na API

O servidor identifica o titular pelo principal autorizado. A composição registra um único adaptador de carteira para todas as portas. Os casos de uso recebem somente as capacidades necessárias. A seleção do banco permanece na configuração do servidor.

| Capacidade | Responsabilidade |
| --- | --- |
| `IPortfolioReader` | Ler o livro, as posições e a cobertura do titular em uma revisão consistente |
| `ILedgerReader` e `IMarketEvidenceReader` | Separar o extrato da consulta de evidências. O handler confere titular e revisão antes de consultar o mercado |
| `IPortfolioCommitter` e `IPortfolioProjection` | Confirmar lançamentos ou publicar somente posições e resumo. Ambas usam a mesma transação para livro, revisão, projeção e recibo |
| `IPortfolioProducts` e `IPortfolioAlerts` | Criar produtos com recibo e enriquecer a leitura e exportação JSON com alertas do banco nomeado após o corte |
| `IOperationReceipts` e `IImportProgress` | Consultar ou cancelar uma intenção e recuperar o manifesto de uma importação |
| `IPortfolioRecovery` e `IPortfolioMaintenance` | Consultar, retomar, zerar, restaurar e manter as cópias. A execução das rotinas usa a extensão com reserva |
| `ITaxInputsStore` e `IClassTargets` | Preservar as versões próprias dos ajustes fiscais e das metas |

As portas financeiras e de mercado em `Repositories.cs` não têm implementações padrão. Um adaptador precisa declarar como atende a cada operação. Os provedores sem dados usados nas simulações ficam no projeto de testes.

## Proventos em uma gravação

Entre as operações da carteira, só a reconciliação consulta as fontes de proventos. Inclusão, edição, exclusão, importações e avaliação manual usam `IMarketEvidenceReader` para ler os eventos que a coleta já guardou e publicar os mesmos proventos e provisões. Um ativo sem histórico guardado fica com a base fixa, quando ela o cobre, e é marcado como incompleto. São lidos os eventos dos últimos dez anos, o mesmo alcance da reconciliação.

Custo por gravação, antes da transação: uma leitura por ID para cada ativo negociado do livro, no máximo quatro ao mesmo tempo, sem consulta, índice ou página. Nenhuma execução após a resposta. Em `POST /imports/{id}`, o custo se repete a cada lote.

## Confirmação e recuperação de resposta

Enviar `Idempotency-Key` com 1 a 96 caracteres ASCII alfanuméricos, hífen ou sublinhado e `X-Expected-Revision` com a revisão inteira não negativa do livro. As rotas abaixo usam o prefixo `/api/v1/portfolio`. Uma confirmação versionada avança a revisão uma vez e acrescenta `receipt` à resposta habitual.

| Rota | `receipt.action` | `receipt.transactionId` |
| --- | --- | --- |
| `POST /transactions` | `add` | ID criado |
| `PUT /transactions/{id}` | `edit` | ID editado, que não muda |
| `DELETE /transactions/{id}` | `delete` | ID excluído |
| `PUT /assets/{ticker}/valuation` | `valuation` | Ticker em maiúsculas, inclusive em restauração |
| `POST /reconcile` | `reconcile` | `reconcile` |
| `POST /import` | `import` | `import` |

Na avaliação, `expected` continua sendo a versão da avaliação do ativo. `restore` exige essa versão. O ticker, o corpo tipado, o vencimento, as duas versões e a restauração compõem a intenção. `preview=true` dispensa os cabeçalhos e devolve `updated=false`, sem publicar nem consumir a chave. Na importação clássica com chave, um lote só de duplicatas também publica revisão e recibo. O fluxo por manifesto em `POST /imports/{id}` mantém até 400 linhas por lote e continua usando a revisão do corpo, a ordem, as decisões e os recibos próprios.

`PUT /transactions/{id}` exige os dois cabeçalhos sempre, com ou sem `RequireVersionedCommands`. `PUT` e `DELETE` recusam com 422 o lançamento que não se corrige à mão e a alteração que deixaria o livro inconsistente. As regras estão em [edição de lançamentos](edicao-de-lancamentos.md).

Se a resposta se perder, consultar `GET /operations/{operationId}` com a mesma identidade. A repetição exata retorna HTTP 200 com o recibo original, inclusive depois de excluir o lançamento. Chave cancelada ou reutilizada com outra intenção e revisão desatualizada resultam em 409. A consulta de chave ausente retorna 404 e a de recibo expirado retorna 410 após sete dias. Em uma resposta incerta, um 404 isolado não prova que a gravação terminou. `DELETE /operations/{operationId}` devolve o recibo se já houve confirmação ou registra o cancelamento que impede confirmação posterior.

O servidor resolve os dados externos antes da transação. Na confirmação, relê a carteira, verifica trava, titular, revisão, token e compatibilidade do recibo com a alteração. O token detecta substituições legadas sem incremento de revisão, inclusive mudanças isoladas no histórico de retornos. Uma projeção pendente exige reconciliação. A compra com `customProductId` exige produto do titular com o mesmo ID e código.

## Versões independentes

- `PUT /targets` exige `If-Match` com a versão entre aspas. A primeira gravação aceita `"0"` inclusive sem perfil existente. A operação atualiza apenas `ownerId`, `classTargets`, `targetRevision` e `updatedAt`. A resposta inclui `ETag`. Versão divergente retorna 409 e cabeçalho ausente ou inválido retorna 428.
- Ajustes fiscais validam a revisão do livro, a época de importação, a versão dos ajustes e o token antes da confirmação. O handler usa a data civil de São Paulo. As alterações de metas e ajustes fiscais preservam a revisão financeira.
- Reset e restauração continuam vinculados à prévia, ao manifesto, à trava e à revisão de origem. A consulta de recuperação usa `GET /reset/{id}`.

## Ativação, custo e reversão

`Portfolio__RequireVersionedCommands=true` exige os dois cabeçalhos nos comandos da tabela e devolve 428 com `operation_precondition_required` se faltar algum. A opção fica desligada por padrão no código e está ligada em produção: conferida no serviço do Cloud Run em 02/01/2027. Sem chave, o modo compatível protege a confirmação pelo token e pela revisão lida pelo servidor, mas não oferece recibo recuperável nem deduplicação de reenvios. Habilitar a exigência somente depois da atualização dos clientes. Desativá-la preserva os recibos e as revisões já publicados. Nenhuma dessas opções reabre a escrita direta pelo SDK.

Cada comando com chave consulta o documento do recibo antes da leitura da carteira e o verifica novamente na transação. Se a leitura já trouxer revisão diferente da esperada, o caso de uso verifica o recibo antes de declarar conflito. A gravação de metas lê o perfil e o documento de revisão para validar a trava. A gravação fiscal relê o livro completo na transação, incluindo páginas de até 250 documentos por coleção, para cobrir escritores sem revisão. As leituras usam IDs de documento e ordenação por ID. Não há nova tarefa após a resposta. Os bytes variam com a carteira e o histórico. O custo de produção e a redução de leituras pertencem à medição da E06.

Em incidente, pausar os fluxos afetados com `Portfolio__PauseTransactions` e `Portfolio__PauseImports`. Manter disponíveis as consultas de recibo e manifesto. Conferir a última revisão confirmada antes de retomar. Reverter a configuração não desfaz os dados. Usar uma operação autorizada de correção ou a restauração validada para o reset correspondente.

## Verificação local

Em 26/12/2026, os três testes iniciais reproduziram a avaliação que aceitava revisão vencida, a ausência de recibo na importação clássica e a falta de bloqueio no modo estrito. Após a correção, passaram 141 testes focados em Release, sem ignorados. A suíte Operations passou nos dez casos da rodada final no emulador, incluindo a corrida de avaliações, alterações legadas do histórico, primeira gravação de metas e isolamento entre titulares.

Os testes de autoridade estão em [PortfolioAuthorityTests.cs](../../tests/CompreiNoTopo.Tests/Infrastructure/PortfolioAuthorityTests.cs) e os de calendário e versão fiscal em [TaxPortfolioHandlerTests.cs](../../tests/CompreiNoTopo.Tests/Application/TaxPortfolioHandlerTests.cs). Para repetir as integrações, seguir o [roteiro local da E01](../referencia/contratos.md#reproduzir). Esta etapa não publica a API, não ativa a exigência em produção e não comprova o corte de clientes legados.
