# Segurança: identidade, sessão e ativação

Candidato validado localmente em 26/12/2026. A ativação remota está em validação. A revisão inicial da API é `00060-z8n`. Esta página substitui as instruções de IAM e credencial compartilhada anteriores. Para desenvolvimento, consulte [AGENTS.md](../../AGENTS.md) e [como executar os testes](../referencia/contratos.md).

## Conversão do projeto concluída

O titular já converteu `manifest-camera-vlhpf` e o faturamento está habilitado. As permissões efetivas para IAM, Cloud Run e regras dos dois projetos foram verificadas. As orientações abaixo documentam a conversão concluída. Não repetir o upgrade. O segundo projeto reúne o Firebase Auth, o banco nomeado e o serviço do protótipo. Criar outro login ou outro projeto não transfere esses recursos.

1. Com a mesma conta Google, abra [o projeto atual](https://console.cloud.google.com/welcome?project=manifest-camera-vlhpf). Confirme o ID `manifest-camera-vlhpf`. Procure **Fazer upgrade** também pelo [Firebase](https://console.firebase.google.com/project/manifest-camera-vlhpf/overview) se necessário.
2. A [conversão do Starter Tier](https://docs.cloud.google.com/docs/starter-tier) preserva o projeto e os recursos, transfere controle do IAM e requer aceite de termos e vínculo de faturamento. Revise os recursos antes de confirmar. O faturamento passa a seguir o uso. O orçamento de US$ 5/mês da futura migração PostgreSQL continua separado. Se não aceitar a cobrança, pare aqui, sem apagar o projeto ou criar um Firebase vazio.
3. Se decidir converter, selecione a conta de faturamento apropriada. Preserve as cotas atuais. Configure [alertas de orçamento](https://docs.cloud.google.com/billing/docs/how-to/budgets) filtrados por projeto. Alertas sozinhos não interrompem gastos. Confirme o controle do [IAM](https://console.cloud.google.com/iam-admin/iam?project=manifest-camera-vlhpf). Com o mesmo usuário autenticado no gcloud, o restante pode ser feito sem transmitir credenciais.

## Mudanças operacionais em ordem

### 1. Retirar o serviço do protótipo

O Cloud Run `comprei-no-topo` de `manifest-camera-vlhpf` em us-west2 estava público no levantamento, revisão `00003-x62`, mínimo 0. O último registro de requisição encontrado nos 30 dias foi em 20/12/2026 UTC. A ausência de chamadas recentes não comprova desativação. O Flutter Web no Render e a API `comprei-no-topo-api-dotnet10` são serviços distintos.

O Cloud Run bloqueou a alteração reversível da política de invocação. Com autorização do titular, foi excluído somente esse serviço. A API de controle e o endereço anterior retornaram 404. A API e o Flutter Web responderam 200. O banco nomeado foi preservado. Não excluir o projeto, usuários, banco, arquivos ou histórico. A permissão de clientes antigos é encerrada também nas regras abaixo.

### 2. Separar as identidades

A conta de serviço `cnt-api-runtime@comprei-no-topo-api.iam.gserviceaccount.com` foi criada sem chaves de usuário e validada na API publicada. A variável do GitHub e os vínculos abaixo foram conferidos. A conta Compute permaneceu apenas com o papel de build `roles/run.builder` no projeto da API. Use a [identidade de serviço](https://docs.cloud.google.com/run/docs/configuring/services/service-identity) e ADC. Evite chaves JSON, Editor e Owner para a aplicação.

| Destino | Concessão à conta de execução | Teste |
|---|---|---|
| Firebase em `manifest-camera-vlhpf` | Em [Papéis](https://console.cloud.google.com/iam-admin/roles?project=manifest-camera-vlhpf), criar `cntAccountStatusReader` com somente `firebaseauth.users.get`. Em [IAM](https://console.cloud.google.com/iam-admin/iam?project=manifest-camera-vlhpf), conceder o papel a essa conta | [accounts:lookup](https://docs.cloud.google.com/identity-platform/docs/reference/rest/v1/projects.accounts/lookup) via ADC com usuário de teste. O papel permite consultar contas do projeto. O servidor só solicita o UID autenticado, sem persistir a resposta |
| Identity Toolkit API em `comprei-no-topo-api` | Ativar `identitytoolkit.googleapis.com` também no projeto da conta de execução, além do projeto do Firebase. Não é papel de IAM. Ativada em 30/12/2026 | Uma rota `current`, como `GET /api/v1/admin/system/status`, responde 200. Com a API desativada, todas as rotas `current` respondem 503 `IDENTITY_UNAVAILABLE`, mesmo com o papel acima concedido |
| Firestore `(default)` de `comprei-no-topo-api` | `roles/datastore.user` limitado ao banco da API | Validar leitura e transação com dados de teste |
| Firestore nomeado `ai-studio-compreinotopo-d38a7977-39d6-49f9-a2bb-429b57ab36c8` de `manifest-camera-vlhpf` | `roles/datastore.user` com condição limitada a esse banco. Autorizado pelo titular em 31/12/2026 para a cópia da lista de acesso. O IAM não limita por documento: a permissão alcança também perfis e alertas, e a API só grava `system/access` | Salvar a lista em `PUT /api/v1/admin/access` e conferir `revision` e `allowed` na cópia. Sem a permissão, retirar alguém da lista responde 503 |
| Secret Manager do projeto da API | `roles/secretmanager.secretAccessor` em cada segredo necessário, individualmente. Hoje OAUTH_JWT_SECRET, BRAPI_TOKEN e GEMINI_API_KEY. GA_API_SECRET, da medição de produto, só é referenciado quando a variável `GA_MEASUREMENT_ID` do repositório tem valor: conceder a leitura dele antes de criar a variável, à conta da API e à do executor de rotinas. Incluir o opcional de Dados de Mercado somente se configurado | Conferir referências e inicialização sem imprimir valores. Negar o segredo antigo de sincronização |
| Volumes somente leitura da API | `roles/storage.objectViewer` em cada bucket `comprei-no-topo-api-market-213953763714-us-west2` e `comprei-no-topo-api-twr-213953763714-us-west2` | Conferir montagem e leitura em ambos |

O deploy usa WIF e `github-cloudrun-deployer`. O poder de atuar como outra conta (`iam.serviceAccounts.actAs`) foi limitado às identidades de execução e de build. O implantador perdeu a leitura global de segredos. A conta de migração não participa desta etapa. Registrar permissões antes/depois e dependências de outras revisões antes de reduzir concessões antigas, inclusive Editor da conta Compute. Não retirar permissões de outras cargas às cegas.

### 3. Confirmar a política e a retenção dos bancos

Ambos estão em us-west2. Inventário de índices compostos vazio em ambos na consulta. Os arquivos de índices em [tools/firestore](../../tools/firestore) documentam essa observação. Revisar exceções de índice por campo e TTL antes de qualquer aplicação. Não substituir o inventário remoto por um arquivo vazio.

- API `(default)` em `comprei-no-topo-api`. Livro, recibos, projeções e dados compartilhados passam pelo servidor. Não havia release de Rules na consulta. Aplicar [api.rules](../../tools/firestore/api.rules) somente nesse banco. SDK cliente sem acesso. IAM rege a API e a autorização do titular é obrigatória no servidor.
- Firebase `ai-studio-compreinotopo-d38a7977-39d6-49f9-a2bb-429b57ab36c8` em `manifest-camera-vlhpf`. Flutter usa `instanceFor` com o banco explícito. O [modelo](../../tools/firestore/named.rules) exige e-mail verificado e autorizado, pela lista do deploy ou pela cópia de `system/access` que a API grava nesse banco, titular no caminho e regras por campo. Preserva perfil, preferências, notas, alertas, produtos personalizados e resumos de mercado. Em `journey`, aceita até 12 degraus de renda e um fechamento mensal por gravação, dos quatro meses mais recentes em UTC. Um mês fechado não muda e só sai na poda de 60. Em `layout`, aceita a organização das telas, conferida na forma e só quando muda: até 64 superfícies em `phone` e em `large`, `nav.order` de até 16 textos e `nav.bar` de 4. O conteúdo de cada superfície não é validado. `analyticsEnabled` e `analyticsNoticeSeen`, da medição de produto, são booleanos opcionais. O Firestore avalia no máximo 1.000 expressões por pedido: alterar 12 degraus no maior perfil, por quem entra pela lista da plataforma, deixa folga para cerca de 5 condições simples no emulador, portanto meça antes de acrescentar condições ao perfil. Em `priceAlerts`, o titular não grava `lastFiredAt` nem `firedValue`. Em `notices`, lê, marca como lido e apaga, e só o servidor cria. Em `devices`, gerencia os próprios aparelhos. Em `safety/street`, grava a chave, o sal e o pedido pendente do modo rua: o sal não muda, o documento não é apagado e as regras não impõem a espera de 1 hora. Em `trustedNetworks`, gerencia as redes seguras, só com hashes: o limite de 10 redes e o formato de cada ponto são do app. O campo opcional `pointLabels` dá nome a até 12 pontos, todos presentes em `points`, e o tamanho de cada nome é do app. Impede gravação direta em ativos, transações e ajustes de eventos. E05 conclui a centralização das escritas financeiras.
- Guardar a referência da release ativa e comparar com a candidata. Em contexto protegido com a lista de investidores `ALLOWED_EMAILS` já injetada, executar `node tools/firestore/render.cjs`. Usar apenas `named.rendered.rules` no banco nomeado. O modelo com marcador negaria acessos válidos. Não registrar, versionar ou distribuir a lista. Remover o arquivo temporário após o uso.
- Conferir custo e configurar [TTL](https://docs.cloud.google.com/firestore/native/docs/ttl) para `expiresAt` dos grupos `oauthCodes`, `taskRuns` e `jobRuns` no banco da API. Em `jobRuns`, só o recibo dos alertas tem o campo: sete dias. Os demais não expiram, porque a mesma versão pode ser pedida de novo. Exclusões TTL contam no custo e são assíncronas. O código PKCE expira em dois minutos e é consumido por transação. O recibo da tarefa tem retenção de sete dias. A validação da autorização independe da remoção física.

#### Cópia da lista de acesso: exceção, ativação e retorno

**Exceção.** Até 31/12/2026, `cnt-api-runtime` não podia gravar no banco nomeado. O titular abriu essa exceção para que a liberação pela tela valha também no acesso direto do app: são dois bancos em dois projetos, e uma regra só consulta documentos do próprio banco. A conta grava ali apenas `system/access`, mas o limite é do código: o IAM alcança o banco inteiro.

**Ativação.** A concessão no IAM e a publicação das regras são do titular. Conceder antes do merge evita a janela da segunda linha.

| Ponto | O que acontece |
|---|---|
| Permissão concedida, API antiga | Nada muda. A versão antiga não grava no banco nomeado |
| API nova, sem a permissão | Ninguém é liberado a mais. Retirar alguém responde `503`, e a lista não muda. Incluir ou mudar só administradores funciona na API, e a cópia fica pendente, com o aviso `Cópia das listas de acesso não gravada` no log a cada leitura da lista (até uma por minuto e por instância) |
| API nova, com a permissão, regras antigas | A lista é copiada na leitura seguinte, em até 60 s com tráfego, ou na próxima gravação. O acesso direto segue só pela lista do deploy, porque as regras antigas não leem a cópia |
| Regras novas, sem a cópia | Vale só a lista do deploy, sem erro para quem está nela |
| Regras novas, com a cópia | Quem está na lista da plataforma acessa os próprios dados. Quem é retirado perde o acesso no pedido seguinte |

Antes de publicar as regras, conferir no console que `system/access` do banco nomeado existe e tem só `revision` e `allowed`, com a revisão mostrada na tela de acesso. Se a lista nunca foi gravada (revisão 0), não há cópia a esperar.

**O que o administrador vê sem a permissão.** Ao retirar alguém, a tela recebe `503`. O corpo não diz a causa: conferir a permissão no IAM antes de insistir. Se o `503` vier depois de a cópia já ter perdido o e-mail, a pessoa continua na lista sem o acesso direto, até a próxima gravação da lista.

**Retorno.**

1. Só o acesso direto: publicar no banco nomeado a release anterior das regras. A cópia pode ficar, porque ninguém a lê.
2. A lista da plataforma inteira: publicar a revisão com `CONFIG_SOURCE=env` e só então apagar `system/access` do banco nomeado. Na ordem inversa, a API refaz a cópia.
3. Retirar a permissão ou reverter o código: publicar antes as regras anteriores e apagar a cópia. Uma cópia parada continuaria liberando quem fosse retirado depois.

### 4. Preparar a publicação e verificar a revisão

1. Executar as suítes da [E01 atualizadas](../referencia/contratos.md) e o contrato Flutter com a captura da API. Verificar os projetos e nomes dos bancos no artefato. Reservar uma janela entre coletas. A mudança de workflows em main afeta agendamentos. O fluxo de investidores também roda após deploy bem-sucedido.
2. Conferir na revisão candidata `FIREBASE_PROJECT_ID`, `FIRESTORE_PROJECT_ID`, `FIRESTORE_DATABASE_ID`, `ALLOWED_EMAILS`, `ADMIN_EMAILS` e chave OAuth de pelo menos 32 caracteres. `PUBLIC_API_ORIGIN` é uma origem HTTPS sem caminho. `CORS_ALLOWED_ORIGINS` contém as origens exatas do Flutter separadas por vírgula. `OAUTH_REDIRECT_URIS` contém pares exatos cliente=URI separados por vírgula. Scalar depende de desenvolvimento ou ativação explícita. O protótipo não é cliente permitido.
3. Só após validar as permissões, criar a [variável do repositório](https://github.com/brunoborghi/comprei-no-topo-api/settings/variables/actions) `GCP_RUNTIME_SERVICE_ACCOUNT` com o e-mail da conta dedicada. Preservar `GCP_SERVICE_ACCOUNT` para deploy. O workflow substitui as referências aos segredos na nova revisão, portanto conferir antes a lista completa e os volumes. O [workflow](../../.github/workflows/deploy-cloudrun.yml) usa [cloud_run.py](../../tools/deploy/cloud_run.py) para publicar sem tráfego. O script preserva as variáveis da revisão em serviço e aplica os valores do GitHub como dados estruturados em arquivo temporário privado fora da árvore enviada. Nunca inserir aspas nas listas nem separar campos manualmente por vírgulas. O script confere a configuração relida no Cloud Run, a identidade e as referências de segredo. Testa health, preflight da origem do Render e recusa do perfil anônimo na URL marcada. Só então promove a revisão pelo nome exato. Se o teste público falhar, retorna à revisão anterior desde que o tráfego ainda esteja na candidata. Para testar as condições de publicação e reversão, use `python3 -m unittest discover -s tools/deploy -v`.
4. Validar as regras e a API com duas contas de teste. Conferir perfil e alertas, exportação, gravação permitida, leitura alheia negada, revogação, 403 administrativo sem encerrar a sessão e 503 em indisponibilidade da verificação. Conferir logout durante carga e troca A → B. Os recibos privados de A só reaparecem para A. Publicar em conjunto a API, o Flutter compatível e as regras de cada banco com as verificações repetidas na versão servida.
5. Conferir as três coletas existentes sem novo cron. OIDC do GitHub exige emissor, audiência `urn:comprei-no-topo:market-sync`, repositório e ID, main, arquivo e execução. Cada workflow só aciona sua rota. Confirmar resultado real único por execução e tentativa, replay negado e antiga credencial recusada. Uma reserva antes de processar impede reuso mesmo após falha. Conferir os efeitos antes de nova tentativa. Só então desativar a credencial antiga nos provedores e reduzir acessos remanescentes.

## Coleta oficial da B3

A tarefa `sync-official-market-data.yml` usa a identidade de `main` e os ativos das carteiras autorizadas, que a API descobre. Um recibo comprova a reserva da tentativa. Para aceitar a coleta, conferir também `synced=true`, `pending=[]`, os totais de COTAHIST e proventos e os dados efetivamente persistidos. Para o conjunto padrão, esperar 20 de 20 em cada total e zero lacunas na partição anual. Nos primeiros dias de janeiro, a partição do ano novo pode trazer `status` `not_published`, e os totais vêm do ano anterior. `changed` conta observações alteradas, inclusive pela identificação da fonte.

### Como interpretar o arquivo anual

O [leiaute da B3](https://www.b3.com.br/data/files/33/67/B9/50/D84057102C784E47AC094EA8/SeriesHistoricas_Layout.pdf) especifica 245 posições e o total com cabeçalho e rodapé na seção 3.3. O [ZIP de 2015](https://bvmf.bmfbovespa.com.br/InstDados/SerHist/COTAHIST_A2015.ZIP) segue essa contagem. Os de [2025](https://bvmf.bmfbovespa.com.br/InstDados/SerHist/COTAHIST_A2025.ZIP) e [2026](https://bvmf.bmfbovespa.com.br/InstDados/SerHist/COTAHIST_A2026.ZIP) observados em 26/12/2026 contam apenas os registros de tipo 01. O leitor confere essas duas contagens exatas, identificação e data de geração iguais nas extremidades, datas de negociação, campo de fechamento e presença dos meses encerrados. A contagem isolada é ambígua para uma diferença de dois registros. Conservar o ZIP de diagnóstico e comparar a extração com uma segunda leitura antes de corrigir dados.

Na cópia de 2026, o nome do emissor na linha 1.962.637 contém um Â em UTF-8. O leitor aceita bytes excedentes somente se o campo NOMRES, posições 28 a 39, decodificar estritamente em 12 caracteres sem deslocar os campos seguintes. Uma linha inválida, inclusive de outro ativo, invalida a partição antes de qualquer gravação.

### Como interpretar os proventos

A consulta oficial usa a B3 a cada tentativa. Aceita radicais alfanuméricos como B3SA e encaminha as units conhecidas, incluindo KLBN11, ao suplemento de empresas. Distingue a unit da ação preferencial pelo ISIN. Uma única resposta do emissor correspondente com `cashDividends: []` confirma apenas a ausência de eventos na janela consultada. Isso conta como ativo verificado, preserva a escolha e o histórico e não cria um documento vazio. Suplemento inválido, classe sem correspondência, erro HTTP ou indisponibilidade mantêm a pendência. Uma fonte secundária não pode comprovar a atualização da B3. O histórico mesclado aceita até 1.000 eventos por ativo. Acima disso nada é gravado e a etapa fica pendente. O log do executor traz o motivo (`history_cap`, `missing_payment_date` ou o tipo da falha), sem o ticker.

### Validar e reverter

1. Executar os testes [da E01](../referencia/contratos.md#reproduzir). Conferir os casos de `OfficialSeriesTests`, `B3OfficialMarketDataServiceTests` e `OfficialDividendSyncTests`, inclusive a repetição no emulador em Operations.
2. Antes de uma correção, guardar fora do Git uma referência protegida dos campos compartilhados dos símbolos afetados. Registrar a revisão, sem copiar carteiras ou identidades de revisores. Depois do deploy, conferir a revisão ativa e disparar uma única vez a tarefa existente. Conferir recibo, resposta, meses, origem, parcelas e manutenção dos históricos.
3. Em divergência, pausar a publicação por `Market:PauseOfficialPublication` e voltar à revisão segura. Reverter o código não restaura dados. Comparar cada revisão afetada em `monthlyCloses/{ticker}/seriesRevisions` com a referência, inclusive a origem anterior. Para proventos, comparar o documento de `corporateEvents` com a cópia anterior. Restaurar somente as diferenças confirmadas, por transação condicionada à versão da escrita. Se houver versão posterior, interromper para conciliar. Verificar a leitura antes de retomar. Manter os recibos de tentativas anteriores.

## Quando a rota da carteira é `current`

Critério deduzido da classificação já existente na matriz em 29/12/2026, para aplicar também a novas rotas. A validação é por rota: `statements/import` é `current` inclusive sem `?mode=migrate`.

| Validação | Operação | Rotas da carteira |
|---|---|---|
| `current` | Leva o livro inteiro, ou retira, substitui ou repõe lançamentos em lote a partir de uma cópia | `export`, `reset`, `reset/{id}`, `reset/{id}/restore`, `statements/import`, `statements/migrations/{id}/revert` |
| `token` | Leitura comum, prévia, inclusão (inclusive `import` e `imports/{id}`) e alteração de um registro por vez (inclusive `PUT` e `DELETE` de `transactions/{id}`) | As demais |

Em `current`, conta revogada, desativada ou com sessão anterior à revogação recebe 403 `ACCESS_REVOKED`. Se a consulta da conta falhar, a resposta é 503 `IDENTITY_UNAVAILABLE` e nada é lido ou gravado no livro. Em `token`, a revogação só vale quando a credencial expira. Retirar o e-mail da lista de investidores bloqueia as duas na revisão que recebe a nova lista. `AccessTests` fixa a relação de rotas `current` da carteira.

## Critérios para encerrar

A [matriz](../../src/CompreiNoTopo.Api/Security/access.csv) classifica todo método e alias em público, de investidor, administrativo ou de tarefa. Como ler está em [Matriz de acesso](../referencia/matriz-de-acesso.md). OpenAPI é servido separadamente. A coluna `current` exige revalidação do usuário a cada chamada. O teste de identidade local usa assinatura de teste, recibo real no emulador e coleta pausada. Ele comprova autorização e recusa do replay. O resultado real da coleta depende da ativação.

Registrar versões servidas, regras, permissões finais, resultados de duas contas e IDs das três execuções sem conteúdo privado. Se uma verificação falhar, interromper a promoção. Conservar ou restaurar a última configuração segura, suspender a operação afetada quando o retorno reabrir acesso indevido e reconciliar recibos antes de repetir uma tarefa. Não reabrir o protótipo, restaurar escrita livre, conceder Editor ou habilitar indiscriminadamente o segredo anterior.
