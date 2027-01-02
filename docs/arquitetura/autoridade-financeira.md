# E05 · Autoridade financeira e corte dos dois Firestores

A revisão é candidata. O ensaio usa o Firestore Emulator e titulares sintéticos. Não confundir o resultado local com a situação dos dados reais. O pré-requisito de [recuperação do fluxo da B3](https://github.com/brunoborghi/comprei-no-topo-api/actions/runs/51973501960) foi atendido na versão anterior.

- [Portas, revisões e recibos](portas.md)
- [Rotinas, reservas, ensaio sem publicação e reversão do executor](rotinas.md)
- [Regras de acesso e identidade](seguranca.md)
- [Ferramenta de conciliação](../../tools/authority/firestore_cutover.py) e [critérios de comparação](../../tools/authority/authority.py)

## Origem por dado

| Dados | Autoridade após o corte | Comportamento |
|---|---|---|
| Lançamentos, posições, produtos e ajustes | `comprei-no-topo-api`, banco `(default)` | O proprietário vem da sessão. A revisão e o token da leitura completa protegem a confirmação. A API devolve os ajustes em `corporateEventOverrides` no snapshot e no JSON. O Flutter não tinha editor de overrides por SDK |
| Metas de classe e perfil financeiro | Perfil financeiro do mesmo banco da API | `If-Match` e `targetRevision` independentes da revisão do livro. Não copiar o perfil de identidade inteiro |
| Recibos, lotes, cópias e fiscal | API | Manter a tipagem, a titularidade, a versão, a época e a trava de transferência. Uma divergência de dados operacionais exige resolução explícita |
| Preferências, notas e alertas | Banco nomeado de `manifest-camera-vlhpf` | Regras verificam titular e campos. O servidor pode enriquecer apenas a leitura da carteira e a exportação JSON com o banco nomeado por `Portfolio__NamedAlerts=true`. A conta da API precisa de leitura aprovada nesse banco. O SDK continua responsável pelos alertas |
| Séries, eventos e referências de mercado | Firestore da API | Somente a identidade autorizada da tarefa publica, com o controle de geração das reservas |

A leitura complementar do servidor limita alertas a 100 com sentinela de excesso em 101 e ordem padrão por documento. Confere o titular de cada item. O erro de acesso não equivale a uma lista vazia. Não requer índice composto. A consulta de alertas não participa do cálculo de saldo. Preservar `ReadToken` enquanto a cobertura dos caminhos legados estiver em validação.

## Contrato de cadastro

`POST /api/v1/portfolio/custom-products` exige `AllowlistedInvestor`, permissão `portfolio:write`, `Idempotency-Key` e `X-Expected-Revision`. Os campos são `id`, `code`, `name`, `category`, `institution`, `curveType`, `rateValue`, `taxRegime` e `notes`. Os dois últimos são opcionais. O corpo recusa campos adicionais, inclusive titular e carimbos do servidor. O identificador estável deve ser seguro e único. O código não pode duplicar um produto do mesmo titular. A resposta 200 devolve `receipt`, ação `custom-product`, ID do produto em `transactionId` e a nova revisão.

A transação grava o produto, a revisão e o recibo. Uma projeção já íntegra pode ser mantida apenas para um novo produto sem movimentos ou posições vinculados. Uma projeção pendente continua pendente. O comando usa uma leitura completa inicial e valida o recibo e o livro novamente dentro da transação. Cada página cobre até 250 documentos ordenados pelo ID. Não há chamada ao provedor financeiro durante a transação. Em resposta perdida, confirmar a tentativa por `GET /api/v1/portfolio/operations/{operationId}` e conferir a revisão oficial antes de reenviar. Um ID com outra intenção resulta em 409.

## Ensaio reproduzível

Com as dependências e o JAR verificado de [E01](../referencia/contratos.md), executar os verificadores de arquitetura, a compilação Release e a suíte unitária. Executar a integração completa com `tools/verify-integration.ps1`. A opção `-Suite Authority` inicia dois projetos sintéticos na mesma instância local em 127.0.0.1, porta 18589. Usa Python 3.12, sem pacotes adicionais. Testa inclusive uma subcoleção com pai ausente, resposta perdida, retomada, reversão e alteração fora do plano. Os testes de `Rules` tentam ler, listar, criar, alterar e apagar documentos tanto com o titular quanto com outra conta. O perfil com metas remanescentes fica bloqueado, portanto o corte exige a conferência dos perfis.

O ensaio local de `archive-legacy` passou em 14 testes unitários e um cenário no emulador. A tentativa com `updateTime` vencido foi recusada. O teste comparou os carimbos da API e das subcoleções antes e depois de aplicar e reverter a política. Todos permaneceram iguais.

## Política aprovada para o corte · opção 1A

Selecionar **`--policy archive-legacy`** ao gerar o inventário. A carteira existente na API permanece integralmente como está, inclusive metas, revisões, recibos e projeções. Nenhum dado do banco nomeado é incorporado. As subcoleções financeiras legadas permanecem no lugar, protegidas pela negativa de acesso nas Rules. Alertas, notas, preferências e carimbos armazenados como campos permanecem intactos.

O único destino de escrita é o perfil `users/{uid}` já existente no banco nomeado. A máscara de atualização é a interseção entre seus campos de primeiro nível e `classTargets`, `targetRevision`, `fireTarget`. Cada perfil com metas recebe uma confirmação condicional por `updateTime`. Perfis sem metas não recebem escrita. A ferramenta preserva a imagem tipada anterior completa em `plan.source`. O manifesto identifica a origem de cada documento, seu resumo e a máscara autorizada. A aplicação e o retorno reconstroem a proposta, revalidam os titulares, exigem estado reconhecido e conferem o conteúdo dos dois bancos ao final.

O comando de inventário de produção exige política explícita antes de consultar os bancos. A política `merge` mantém o comportamento anterior de incorporação para outros cenários. Ela pode gravar na API e alterar a revisão financeira. Não utilizá-la neste corte. Manifestos antigos de versão 1 também têm a semântica de incorporação. Gerar novo inventário de versão 2 com a política aprovada. As etapas seguintes utilizam a política protegida pelo resumo do manifesto.

## Procedimento de ativação

1. Confirmar o fluxo B3 no Cloud Run com `synced=true`, contagem positiva, recibo de tarefa e histórico sem retenção. Identificar revisões de API, clientes, regras e agendas. Revisar o inventário preliminar antes de reservar a janela. Manter o acesso por token de identidade e limitar a conta de migração aos dois bancos e à consulta administrativa de identidade necessária.
2. Preparar a API candidata e o cliente compatível. Fazer a transição de executores segundo o [roteiro de rotinas](rotinas.md), impedindo sobreposição com revisões que desconhecem reservas. Antes do corte de dados, drenar os executores, travar o tráfego autenticado pela configuração `Portfolio__FreezeForMigration=true`, aplicar bloqueio temporário de SDK nos dois bancos e verificar ausência de escritas em curso. A configuração de congelamento mantém a saúde e as negativas anônimas. Pausar apenas compras é insuficiente.
3. Com a origem estável, gerar o inventário final e conservar o arquivo e o resumo em locais privados separados. O arquivo contém informações financeiras completas e é também a imagem para retorno. Não o incluir em Git, logs, capturas públicas ou anexos. Em Windows usar diretório com ACL restrita ao operador. Em POSIX o diretório não pode conceder acesso a grupo ou outros. Proteger com criptografia do disco. A ferramenta não substitui a cópia independente de recuperação.
4. A leitura inclui a união dos UIDs e a árvore das subcoleções, inclusive pais ausentes e partes de backup. Conferir identidade Firebase ativa e verificada, formato de UID, titularidade dos documentos e ausência de transferência. Em `archive-legacy`, todos os documentos do banco nomeado precisam de `ownerId` igual ao UID do caminho. Uma pendência bloqueia todo o plano. Após qualquer correção gerar **novo** inventário. Divergências econômicas entre os bancos são preservadas no arquivo privado, sem somar nem comparar investimentos para incorporação.
5. Conferir a simulação do retorno com dados isolados, validar a política e a máscara de cada perfil e proteger o arquivo anterior antes de aplicar. Comparar o estado final exato. Confirmar que não houve escrita na API nem em subcoleções. Se o inventário não encontrar metas no perfil nomeado, a lista de alterações deve estar vazia.
6. Manter os executores drenados. Liberar a API somente para validadores autorizados por um controle de acesso externo já verificado e remover o congelamento nessa revisão restrita. Sem isolamento, manter o congelamento. Conferir cobertura, contagens, montantes, ajustes, alertas, metas, recibos e recuperação. O arquivamento não exige reconstruir projeções. Uma nova reconciliação ou outra operação alteraria a imagem conferida e encerraria a janela de reversão automática. Ativar as Rules finais e validar negativas reais de leitura e gravação pelo SDK. A API precisa de acesso de leitura aos alertas antes de habilitar `Portfolio__NamedAlerts`. Os clientes compatíveis usam o novo contrato. Habilitar `Portfolio__RequireVersionedCommands` somente com os clientes prontos e bloquear versões incompatíveis.
7. Exigir uma única origem ativa, desfazer o congelamento com os dados validados, retomar a agenda pelo controle de geração e conferir uma execução real de cada rotina. Em falha manter a contenção ou executar a reversão correspondente. Registrar versões, horários, situação da agenda e contagens agregadas, sem dados pessoais.

## Ferramenta e segurança de retorno

O utilitário usa os dois destinos fixos do projeto. O padrão é emulador. Apenas a opção explícita `--production` habilita as conexões reais e exige a identidade temporária de migração em `E05_MIGRATION_TOKEN`. A credencial não é argumento de linha de comando. Os exemplos abaixo não selecionam produção. Executar as fases de gravação somente com o tráfego e as tarefas devidamente drenados.

```text
python tools/authority/firestore_cutover.py inventory ARQUIVO_PRIVADO --policy archive-legacy
python tools/authority/firestore_cutover.py apply ARQUIVO_PRIVADO --confirm RESUMO --frozen
python tools/authority/firestore_cutover.py verify ARQUIVO_PRIVADO --confirm RESUMO
python tools/authority/firestore_cutover.py reverse ARQUIVO_PRIVADO --confirm RESUMO --frozen
```

A última linha é a alternativa de retorno. A ferramenta consulta a [árvore de subcoleções](https://firebase.google.com/docs/firestore/reference/rest/v1/projects.databases.documents/listCollectionIds), [lista documentos incluindo pais ausentes](https://firebase.google.com/docs/firestore/reference/rest/v1/projects.databases.documents/list) e confere os [UIDs na identidade](https://docs.cloud.google.com/identity-platform/docs/reference/rest/v1/projects.accounts/lookup). Páginas de 200 e até seis consultas simultâneas somente na descoberta de subcoleções. O vínculo de identidade usa a cota do projeto Firebase. Os lotes são sequenciais, com [pré-condição por documento](https://firebase.google.com/docs/firestore/reference/rest/v1/Write) e [confirmação atômica por banco e lote](https://firebase.google.com/docs/firestore/reference/rest/v1/projects.databases.documents/commit). O levantamento completo é pontual e tem custo proporcional aos documentos e às subcoleções. Não há transação distribuída entre bancos. A flag de congelamento do utilitário é uma declaração do operador. Ela não drena tráfego por si só.

A retomada deriva o último lote confirmado pela igualdade do estado tipado com os prefixos do manifesto. Em resposta perdida, voltar a conferir antes de prosseguir. Antes de reabrir, `reverse` só admite estados conhecidos. Em `archive-legacy`, a reversão repõe somente os campos removidos com os tipos anteriores e a mesma máscara. O carimbo físico do perfil alterado avança. O perfil restaurado com metas volta a ser bloqueado pelas Rules finais. Manter a contenção até resolver a compatibilidade. Depois de qualquer nova operação ou divergência, recusar retorno por cima do estado novo, drenar novamente e reconciliar a versão mais recente segundo o plano de banco. Nunca abrir as duas origens simultaneamente.
