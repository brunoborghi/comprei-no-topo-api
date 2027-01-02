# Leituras da carteira: resumo e extrato paginado

O primeiro item da E06 preserva o livro integral e a política de acesso da E05. A entrada da consulta é `GET /api/v1/portfolio?includeIncomeEvidence=true`. A opção aceita `returnsRevision` para a série atual ou a anterior disponível. Revisão inexistente mantém o conflito 409. O titular vem do principal validado. O corpo permanece privado, sem armazenamento em cache HTTP.

## Adoção e reversão por titular

**Aceite integrado local em 27/12/2026.** A API compatível lê e grava no formato indicado por `consolidated/revision` de cada titular. Sem `ledgerLayout`, mantém documentos individuais. Com valor 1, o [adaptador](../../src/CompreiNoTopo.Infrastructure/Persistence/Firestore/DailyLedger.cs) agrupa até 16 lançamentos do mesmo dia por documento em `transactions`, com orçamento conservador de 64 KiB. IDs e campos tipados ficam em `rows`. O ID externo é o limite superior do intervalo e pode sobreviver à exclusão da própria linha. As contagens, a revisão financeira, os recibos e o progresso de importação permanecem lógicos. A ativação em produção continua separada. As seções posteriores registram a evolução dos ensaios de 26/12.

### Procedimento controlado

1. Antes de qualquer operação remota, conferir autorização, identidade de manutenção com acesso restrito, projeto, banco nomeado, titular, revisão e cópia recuperável. Publicar e conferir o leitor e escritor compatíveis em todas as instâncias e rotinas. Suspender e drenar as mutações. Impedir tráfego de versões antigas. A ferramenta não descobre clientes incompatíveis. Não há rota HTTP de troca.
2. Compilar a solução em Release. Injetar `CNT_LAYOUT_UID` no processo a partir de fonte protegida, sem registrar seu valor. Definir explicitamente projeto, banco e revisão corrente. No ensaio local usar exclusivamente projeto `demo-*` e `FIRESTORE_EMULATOR_HOST` em loopback. Para o [conversor](../../tools/LedgerLayout/LedgerTool.cs), executar somente o plano do sentido pretendido.

```powershell
dotnet run -c Release --no-build --project tools/LedgerLayout -- $project $database $revision blocks --plan
```

3. Conferir revisão, linhas, documentos de origem e destino, lotes e escritas de dados. O plano lê a carteira sem gravar. Exige titular consistente, projeção atual, contagens corretas, histórico válido e ausência de outra transferência. IDs precisam ser ASCII compatíveis, de até 256 caracteres. Datas inválidas, duplicidade ou linha grande demais impedem a adoção. Em janela autorizada, repetir o comando substituindo apenas `--plan` por `--apply`. O processo não registra o livro. Limpar o ambiente ao encerrar.
4. O [procedimento transacional](../../src/CompreiNoTopo.Infrastructure/Persistence/Firestore/FirestorePortfolioLayout.cs) marca `transfer=ledger-layout-v1`. Leituras e comandos do livro ficam indisponíveis durante a troca. Cada lote substitui intervalos inteiros, com até 240 operações de dados e orçamento estimado de 2.000.000 bytes, mais o controle do cursor. Antes de publicar, a API relê o conjunto, confere conteúdo tipado, revisão, titular, quantidades e destino. O novo carimbo de armazenamento invalida bases antigas, prévias, cursores e caches. Conferir abertura, extrato completo sem repetições, totais, fiscal e recibos antes de reabrir o acesso.
5. Em interrupção, manter a janela, conferir o plano e retomar o mesmo destino. Uma adoção incompleta pode ser revertida diretamente. Se a reversão foi interrompida, terminar em `individual` antes de outra adoção. Divergência de conteúdo exige investigação com a cópia protegida. Nunca retirar o marcador manualmente.
6. Para reverter o formato, repetir as verificações com a **revisão atual** e o comando abaixo. Aplicar apenas após conferir o plano. A operação expande a versão mais recente, inclusive inclusões e exclusões posteriores. Revalidar os mesmos resultados. Manter código compatível enquanto existirem titulares em blocos, operações pendentes ou cópias v2 recuperáveis. O leitor aceita cópias v1 e separa progresso físico e total lógico nas v2.

```powershell
dotnet run -c Release --no-build --project tools/LedgerLayout -- $project $database $revision individual --plan
```

### Reproduzir o aceite

Com o emulador verificado, executar [as suítes](../../tools/verify-integration.ps1) `Layout`, `Operations`, `Recovery` e `Workload` em pastas distintas. Usar `Distribution` com o histograma autorizado para o perfil agregado. As [provas de conversão](../../tests/CompreiNoTopo.Tests/Infrastructure/PortfolioLayoutTests.cs) incluem interrupção, divergência, retomada e reversão do estado atual. Repetir no Flutter as capturas HTTP de extrato e restauração da suíte `Layout` e dos controles individuais.

O [verificador](../../tools/check-optimized-blocks.cjs) exige a ida e a volta nas novas cargas, separadas das 86 ações. A E01 passou de 158.933 para 2.491 documentos e o perfil agregado de 100.973 para 11.211. Ambos preservaram 36 escritas recorrentes e os resultados fiscais. A reversão devolveu 1.721 e 1.091 documentos individuais após quatro exclusões. A medição local não demonstra queda de latência ou da fatura.

## Contrato

Sem a opção, ou com valor falso, permanece o corpo anterior. A rota independente `GET /api/v1/portfolio/income-evidence` continua disponível, inclusive o 404 por ausência de arquivo. A projeção gerencial usa o mesmo caso de uso em ambas as respostas. A inclusão recebe a carteira autorizada depois da seleção de retorno, sem acesso ao repositório do livro. Os campos adicionais pertencem ao DTO HTTP, fora do domínio persistido e da exportação.

- Quando a fonte responde, `incomeEvidence.managementOnly` deve ser verdadeiro e `incomeEvidence.revision` coincide com `coverage.revision`. A revisão da série de retornos é um campo distinto. A posição estimada não participa do fiscal.
- Com fonte opcional ausente ou falha de comunicação, a API usa `incomeEvidenceUnavailable: true` sem inventar valores. O orçamento cooperativo da evidência é de cinco segundos. Cancelamento da solicitação principal se propaga. Falha de autorização, cobertura ou consistência do livro continua impedindo a resposta.
- Para reverter, o cliente anterior ainda pode ler os dois recursos. O cliente novo aceita a ausência simultânea dos dois campos em servidores anteriores e usa a rota legada. A mudança dispensa migração e não altera o escritor.

## Abertura e consultas de projeção

| GET em `/api/v1/portfolio` | Comportamento |
|---|---|
| `/summary` | Retorna revisão, titular, época de importação, contagens, instante de publicação, saldo, valor investido e resultado em reais e percentual. Lê revisão e resumo, mais o histórico quando separado. Não lê posições, perfil ou transações |
| `/positions?revision=R&size=50&after=ID` | Página por ID de documento, com 1 a 250 posições e padrão 50. A primeira página omite `after`. Revalida a âncora dentro do titular, consulta até um documento adicional e retorna `nextAfter` nulo no fim. O consumidor confere `total` e reinicia a leitura diante de mudança de revisão |
| `?includeIncomeEvidence=true&useProjection=true` | Contrato integral de abertura com a mesma seleção de resumo. O servidor busca as posições em páginas de 250 e pode reaproveitar os lançamentos. A assinatura Flutter usa esta opção, sem chamadas HTTP extras |

A autenticação e a política de investidor permanecem obrigatórias. Página inválida recebe 400. Resumo ou página sem revisão válida, durante transferência ou com inconsistência observada recebe 409. Cada consulta exige o mesmo titular, revisão e instante de publicação entre os documentos da projeção, a versão aplicável de proventos e contagens válidas. Os índices de ordenação usados aqui são os de ID de documento. Não há índice composto novo nem trabalho disparado após a resposta.

A abertura mantém a visão transacional e a cobertura do livro. Uma carteira legada ou sem entrada válida usa a leitura integral. Uma cobertura pendente não produz uma carteira vazia. Uma divergência de titular ou revisão invalida o uso daquela cópia. A confirmação de comandos, a exportação, a validação fiscal e a restauração continuam exigindo o livro integral. A preparação de reconciliações e exclusões segue as condições da seção [Cálculo e confirmação](#cálculo-e-confirmação).

### Cache e limites

- A aplicação só permite o reaproveitamento com `Portfolio__RequireVersionedCommands=true` e escritor exclusivo da E05. O identificador do documento de estado inclui o banco e o titular. A comparação usa o instante da gravação, a revisão, a época de importação, contagens e valores do resumo. Cada requisição consulta novamente a projeção, perfil, posições e demais coleções. Não guarda respostas HTTP, credenciais, autorização ou DTOs mutáveis.
- Cada réplica mantém instantâneos de lançamentos por até cinco minutos. O peso estimado combina os documentos serializados, identificadores e uma margem por documento. Limites de 32 MiB de peso agregado, 24 MiB por entrada e 20 mil lançamentos. O consumo real de memória do processo precisa ser medido separadamente.
- As publicações regulares trocam o identificador de estado em todas as réplicas. Uma alteração administrativa que burle a revisão pode passar despercebida até outra leitura integral. Se essa leitura detectar uma inconsistência, substitui a cópia local por um bloqueio daquela publicação. Ele é volátil e não se propaga às outras réplicas. Havendo suspeita de escrita externa, definir `Portfolio__DisableOpeningCache=true`, reiniciar todas as réplicas, usar o livro integral e reconciliar antes de reabilitar. As consultas isoladas de resumo e posições são projeções, sem auditoria individual de cada lançamento.
- Para reverter a abertura, basta retirar `useProjection` ou desabilitar o cache no servidor. O formato dos documentos e o mecanismo de publicação permanecem iguais.

### Cálculo e confirmação

A preparação de `reconcile` e `delete` usa a porta explícita `IPortfolioReader.ReadRecalculationBasisAsync`. São dois momentos distintos.

1. **Calcular.** O servidor confere a intenção, o recibo se informado e a revisão esperada. A leitura inicial pode usar os lançamentos imutáveis já conferidos na réplica. A chave e os limites são os mesmos da abertura. Perfil, revisão, resumo, histórico, posições e demais grupos continuam sendo lidos. Uma cópia sem o ID da exclusão leva à consulta integral antes de responder. Sem projeção elegível ou com o cache bloqueado, a preparação volta ao livro integral.
2. **Confirmar.** A transação de publicação relê todos os grupos, incluindo cada lançamento, sem usar o cache. Confere o titular, a transferência, a revisão e o `ReadToken` completo com os instantes de atualização. A mudança de uma linha sem alterar a contagem também invalida o cálculo. Recibo, exclusão, posições, resumo, série, índice do extrato e revisão são confirmados juntos ou não produzem efeito. A resolução por chave de operação permanece a da E05.

Somente após sucesso da transação, a réplica pode reaproveitar os lançamentos verificados que continuaram inalterados. O código usa o resultado da tentativa confirmada. Filtra o ID excluído e exige uma publicação anterior atual, sem adições nem lote de importação. Uma leitura pontual adicional da revisão identifica o instante efetivamente gravado. Ela ocorre antes da resposta, com limite de um segundo e cancelamento vinculado à requisição. A revisão precisa ter avançado uma unidade, com mesmo titular e época, sem transferência ou reset e com as contagens esperadas. Na próxima leitura o resumo deve coincidir também em valores e instante.

Se outra gravação avançar a revisão ou a leitura adicional falhar, a réplica descarta a oportunidade de reaproveitamento. A operação permanece confirmada e o recibo continua consultável. Nenhum dado de controle adicional é gravado. Cada réplica valida seus próprios lançamentos. As limitações quanto a edições administrativas fora do escritor exclusivo continuam valendo.

Para reverter apenas esta otimização, definir `Portfolio__DisableCommandCache=true` em todas as réplicas e reiniciá-las. Para desativar junto o reaproveitamento na abertura, definir `Portfolio__DisableOpeningCache=true`. Ambos os caminhos exigem `Portfolio__RequireVersionedCommands=true` para usar o cache. Sem mudança de rotas, política de acesso, formato de documento ou índice.

### Atualização de consolidados

Inclusão, importação, exclusão, avaliação e reconciliação podem reutilizar os meses iniciais da série anterior de retornos quando a cobertura está completa, a revisão coincide, a versão de qualidade é conhecida e a base de proventos confere. A comparação usa os insumos de cada mês. A primeira diferença exige refazer aquele mês e todos os seguintes. Posições e insumos sem equivalência comprovada continuam no cálculo integral. Os testes comparam o consolidado inteiro, exceto o instante de cálculo, após inclusão posterior, exclusão, correção retroativa, mudança de preço e esvaziamento.

## Extrato paginado no armazenamento

`GET /api/v1/portfolio/ledger` conserva política, parâmetros, moeda e resposta da [E04](extrato.md). O titular vem da sessão. A página tem entre 1 e 200 linhas solicitadas, com padrão de 50. O servidor segue ordenando por data decrescente e ID crescente. O aplicativo recebe os totais da consulta completa em todas as páginas.

### Publicação e leitura

1. Com comandos versionados e paginação ativa, o escritor grava `ledgerDaysV1` junto com `users/{uid}/consolidated/revision`. Usa os lançamentos já conferidos na transação e aplica inclusões e exclusões da mesma publicação. A projeção contém contagens e somas decimais por data, uma identificação das linhas e uma verificação vinculada ao titular e à revisão. O reset descarta a projeção e a restauração pode reconstruí-la. A leitura não grava e não há tarefa posterior.
2. São elegíveis movimentos sem filtros ou limitados por `from` e `to`. O índice é opcional, com teto de 64 KiB, 1.024 datas e 20 mil lançamentos. Datas fora de 1900 a 2200, IDs incompatíveis com a ordenação ordinal ou acima de 256 caracteres, valores absolutos superiores a R$ 1 trilhão ou com mais de dez casas decimais usam o caminho integral. Esses limites evitam truncar o livro ou mudar um total por reagrupamento.
3. A leitura confere estado, resumo, histórico quando separado e totais da revisão em uma transação. O cursor opaco vincula titular, revisão, época de importação, instante de publicação, dia de São Paulo, filtros, tamanho e último ID. O código recusa combinações incompatíveis com 409 e `ledger_restart_required`. O cliente deve descartar as páginas e reiniciar a consulta.
4. Contagens diárias delimitam no máximo três intervalos, o restante de uma data, dias completos e a última data parcial. Cada consulta usa o índice ascendente de `date` e `__name__`, sem deslocamento. A continuação dentro de um dia usa `StartAfter`. A leitura limita cada intervalo à quantidade necessária mais uma sentinela. A ordenação final ocorre só sobre a página. Quantidade, titular, carimbo, datas e somas dos dias completos são conferidos antes da resposta.
5. O início da cobertura vem do primeiro lançamento do livro. O calendário distingue valor nulo antes da cobertura, zero no mês coberto sem movimento e valor conhecido. O CSV relê o livro completo, recalcula o identificador de consulta e só entrega a exportação correspondente. Busca, filtros adicionais, rendimentos, direitos e fiscal conservam as conferências integrais.

### Observabilidade e reversão

O contador .NET `CompreiNoTopo.Ledger/ledger.reads` classifica as consultas pela etiqueta `path`. Os valores são `page`, `full.search`, `full.filter`, `full.income`, `full.rights`, `full.export` e `full.unavailable`. Não registrar titular, texto de busca, cursor ou valores. O contador mede consultas lógicas. A carga usa as mensagens do SDK para medir documentos, ausências, consultas, bytes e escritas.

Uma carteira sem a projeção usa o livro integral até a próxima publicação normal. Um índice indisponível ou divergência na página também exige leitura integral autorizada ou reinício da sequência. A garantia depende do escritor exclusivo da E05. Uma alteração externa fora da janela lida que burle a revisão pode ficar invisível até uma conferência integral. Em incidente, definir `Portfolio__DisableLedgerPagination=true` em todas as réplicas, desligar também o cache de abertura em caso de escrita externa e seguir a [recuperação da carteira](#cache-e-limites). A versão anterior ignora o campo opcional. Uma sequência iniciada no caminho integral pode terminar nesse caminho, e o cliente deve reiniciar uma sequência paginada se o recurso ficar indisponível.

## Ensaio pareado

Após o build Release e a preparação descrita na [E01](../referencia/contratos.md), executar na raiz com o mesmo emulador verificado e Node disponível.

```powershell
./tools/verify-integration.ps1 -EmulatorJar $jar -Suite Operations
./tools/verify-integration.ps1 -EmulatorJar $jar -Suite Workload
```

A suíte de carga executa 86 ações em cada um de oito projetos sintéticos. O CI conserva `workload.json`, `workload-inclusion.json`, `workload-opening.json`, `workload-ledger.json`, `workload-commands.json`, `workload-blocks.json`, `workload-blocks-commands.json` e `workload-blocks-optimized.json`. A suíte Operations também gera `ledger-pages.json`, com 61 movimentos em duas páginas e sua exportação integral. O comparador verifica sequência, limites, escritas, leituras por ação, primeira abertura após publicação e repetições. Na quinta versão e nos três experimentos o interceptador associa as linhas recebidas por consulta ao identificador da transação que emitiu a escrita. Os relatórios guardam contagens e impressões digitais dos dados sintéticos, sem identificadores das transações do banco. No roteiro congelado, os comandos são chamados diretamente sem recibo. A suíte Operations verifica separadamente o caminho versionado, a repetição de chave, um conflito sem recibo, a troca de réplica e a recuperação após falha de leitura do instante gravado. A evidência continua sendo contada na mesma posição mesmo na resposta conjunta. A comparação HTTP usa também uma distribuição em dólar com posição elegível e PTAX sintética.

| Roteiro | Documentos | Escritas | Redução acumulada |
|---|---:|---:|---:|
| Referência | 158.933 | 36 | — |
| Com inclusão | 134.745 | 36 | 15,22% |
| Com inclusão e abertura projetada | 58.911 | 36 | 62,93% |
| Com extrato paginado | 55.564 | 36 | 65,04% |
| Com preparação e publicação verificadas | 34.894 | 36 | 78,04% |

Até a versão do extrato, cinco das 49 aberturas carregaram o livro completo. As outras 44 leram quatro documentos cada. Os ensaios separados de resumo consumiram dois ou três documentos nos sete tamanhos de carteira. As duas páginas de extrato da carga passaram de 3.455 para 108 documentos. Cada uma leu três documentos da projeção, 50 linhas e uma sentinela. Com histórico embutido, o ensaio das carteiras de 249 a 20 mil movimentos leu 53 documentos tanto na primeira quanto na segunda página.

A quinta versão manteve a primeira abertura fria. As outras 48 aberturas usaram quatro documentos cada. Os oito comandos caíram de 27.640 para 13.860 documentos, contando as oito consultas adicionais de revisão. A primeira abertura após cada par de comandos passou a aproveitar a última publicação confirmada. A economia nessas quatro aberturas foi de 6.890 documentos. A preparação da massa de teste nunca fornece uma entrada inicial para a quinta versão.

O limite de 31.786 continua fora do alcance de uma solução que leia fisicamente cada lançamento em cada uma das 11 consultas fiscais e oito confirmações. Só essas duas parcelas somam 18.960 e 13.788 lançamentos, respectivamente. A redução de 78,04% vale para esta carga em uma réplica. A perda da cópia, o vencimento, a troca de réplica ou a indisponibilidade da leitura adicional elevam o custo. Não se atribui economia na fatura pelo resultado do emulador.

O relatório guarda ordenação, limite, deslocamento, retomada e o tamanho dos dados adicionais de escrita. O emulador local não devolveu estatísticas de entradas de índice no ensaio com `explainOptions`. A homologação deve confirmar o plano, as entradas faturáveis, a distribuição real de datas e o custo de ler o campo adicional nas demais rotas. Nenhum índice remoto foi alterado. O ensaio de atualização automática do Flutter é independente destas 86 ações. A meta de aceite continua em no máximo 31.786 documentos com informação equivalente e exige aferição dos custos operacionais.

## Experimento com blocos diários

**A meta de leitura foi alcançada no emulador. O formato permanece experimental.** O construtor público continua lendo um documento por lançamento. Só o construtor interno recebe o adaptador de [blocos de teste](../../tests/CompreiNoTopo.Tests/Infrastructure/DailyBlocks.cs) em projetos `demo-*`. Não há opção de ativação no host, migração ou leitura simultânea dos dois formatos. Descartar o emulador encerra o ensaio.

| Mesmas 86 ações | Documentos | Consultas | Buscas sem documento | Escritas | Redução sobre a referência |
|---|---:|---:|---:|---:|---:|
| Blocos sem reaproveitar o cálculo dos comandos | 3.775 | 341 | 87 | 36 | 97,62% |
| Blocos com preparação verificada | 2.915 | 333 | 87 | 36 | 98,17% |
| Blocos com [reaproveitamento e consulta por intervalo](#reaproveitamento-após-exclusão-e-consultas-do-extrato) | 2.491 | 329 | 87 | 36 | 98,43% |

Na rodada pareada, a versão de comandos leu 10.390.279 bytes, a primeira variante com blocos leu 11.120.019 e a variante com preparação verificada leu 8.442.865. O ganho desta última frente à versão de comandos foi de 18,74% em bytes de documentos. As mensagens de escrita passaram de 39.564 para 39.652 bytes. Os tempos variam com o aquecimento do emulador.

O ensaio agrupa até 16 movimentos do mesmo dia e titular. O ID físico é o maior ID original do grupo. A exclusão do último membro de um bloco ainda ocupado preserva esse limite superior. O extrato consulta por data e limite superior, descarta os IDs já entregues no bloco retomado e valida a linha sentinela. Nos dois pedidos da carga, cada página leu três documentos de projeção e quatro blocos para entregar 50 linhas. Os limites, a ordenação, os totais e a retomada são testados até 20 mil movimentos. O resumo puro permanece em dois ou três documentos.

A cobertura registra a contagem lógica. O token continua incluindo o caminho e o instante de atualização de cada documento físico. A leitura integral valida o titular por bloco e por movimento, datas, intervalos e IDs duplicados. Em cada gravação, o repositório relê todo o livro dentro da transação. A reconciliação reaproveita os blocos imutáveis após conferir o instante de publicação. Uma exclusão parcial altera o instante dos vizinhos. Na sétima versão isso deixa a nova revisão fria. A oitava versão confere o bloco alterado antes de promover a cópia. Os testes de [operações](../../tests/CompreiNoTopo.Tests/Infrastructure/PortfolioBlockTests.cs) cobrem alterações externas com contagem preservada, titular divergente, exclusão no meio de um bloco e repetição de recibo.

A sétima variante faz 24 leituras integrais de 108 blocos, incluindo cinco aberturas frias, 11 consultas fiscais e oito publicações. As duas páginas somam mais oito blocos. As outras coleções respondem pelos 315 documentos restantes. As 18.960 linhas fiscais e as 13.788 linhas auditadas nas transações de gravação continuam presentes. O [comparador](../../tools/compare-portfolio-reads.cjs) confere as impressões digitais das transações e dos 11 relatórios fiscais contra a referência. Conta também bytes dos documentos recebidos e das mensagens de escrita, sem incluir o transporte.

### Limites para adoção

A referência concentra 1.725 lançamentos em uma data. Fora do denominador, uma leitura integral com um, dois, quatro e 16 lançamentos por dia exigiu respectivamente 1.725, 863, 432 e 108 documentos. A economia desaparece no primeiro caso. O formato de teste usa IDs sintéticos e campos pequenos. O limite observado de tamanho não garante que 16 registros reais caibam em um documento.

Antes de propor uma migração, medir densidade e bytes em dados representativos, validar escrita incremental, divisão de blocos, importação retroativa, cópia, restauração e reversão com um escritor por titular. O ensaio rejeita inclusão ou importação pelo adaptador experimental. A homologação deve conferir [limites de documento e índices](https://firebase.google.com/docs/firestore/quotas), testar a [isenção de indexação do mapa de membros](https://firebase.google.com/docs/firestore/best-practices) e medir [entradas de índice faturáveis](https://firebase.google.com/docs/firestore/pricing). O resultado local não permite estimar a fatura.

Para reproduzir, faça o build Release e execute `./tools/verify-integration.ps1 -EmulatorJar <arquivo.jar> -Suite Operations` e depois `./tools/verify-integration.ps1 -EmulatorJar <arquivo.jar> -Suite Workload`, conforme a [E01](../referencia/contratos.md). O script valida a versão do emulador, executa o comparador e falha se faltar qualquer uma das oito versões ou se a meta experimental for perdida.

## Repetição com distribuição agregada

O teste opcional `Distribution` usa o mesmo roteiro de 86 ações em quatro projetos sintéticos. A referência lê um documento por lançamento sem as otimizações, a segunda variante usa as otimizações de comandos, a terceira usa os blocos com preparação verificada e a quarta inclui as duas otimizações descritas abaixo. A comparação de distribuição tem seu próprio denominador. As sete execuções de `Workload` continuam usando 1.725 lançamentos, com limite de 31.786 leituras.

### Privacidade e geração da massa

O [medidor local](../../tools/authority/density.py) recebe pela entrada padrão a imagem E05 previamente autenticada pelo procedimento do operador. Executar apenas em memória e com o manifesto de corte conferido. O medidor recalcula o plano e o destino, verifica as raízes, a política, o titular único, a revisão e a cobertura. Só a coleção de lançamentos da API contribui para o histograma. Não enviar ao emulador ou versionar o arquivo protegido, a imagem aberta, os valores financeiros, os identificadores ou o histograma pessoal.

O [gerador](../../tests/CompreiNoTopo.Tests/Infrastructure/PortfolioDistributionTests.cs) recebe apenas `rows`, `days`, `blocks`, `daysByCount` e `rowBytes`. O histograma associa quantidade de movimentos por dia ao número de dias com aquela quantidade. O exemplo fictício representa 82 movimentos em 45 dias e 47 blocos de até 16 movimentos por dia.

```json
{"rows":82,"days":45,"blocks":47,"daysByCount":{"1":38,"2":5,"17":2},"rowBytes":41003}
```

Os dias e as associações entre datas e IDs são sintéticos, com embaralhamento determinístico de semente 6. O gerador exige pelo menos 55 movimentos para haver uma segunda página após as exclusões. Cada lançamento tem a mesma estrutura de teste e uma nota fictícia. No [modelo de tamanho do Firestore](https://firebase.google.com/docs/firestore/storage-size), o documento sintético com nota vazia ocupa 225 bytes. A soma do preenchimento reproduz a estimativa agregada de armazenamento dos documentos individuais. O tamanho serializado no gRPC é medido separadamente. Cronologia histórica, composição dos ativos, tamanhos individuais, índices e preços reais não são reproduzidos.

### Execução local

Com o build Release pronto, informe o caminho do emulador verificado e do JSON agregado fora do repositório. A suíte usa a porta local 18588, isolada da carga congelada. O comando a seguir grava quatro relatórios sintéticos na pasta indicada.

```powershell
./tools/verify-integration.ps1 -EmulatorJar $jar -Suite Distribution -DistributionFile $histograma -Output $pasta
```

O [comparador](../../tools/compare-portfolio-distribution.cjs) confere a sequência, os totais, os documentos físicos esperados nas leituras integrais, as verificações na gravação e as impressões digitais do fiscal, das linhas e dos meses do extrato. O comparador imprime os valores de `targetMet` antes e depois das otimizações dos blocos. Uma economia inferior a 80% é um resultado válido da investigação. Uma divergência de informação ou uma auditoria omitida invalida a execução.

Antes das duas otimizações, em 26/12/2026, duas execuções com o histograma agregado do corte E05 mediram redução de **86,76%** frente à referência pareada. Frente aos comandos otimizados, a redução foi de **40,02%** em documentos, com aumento de **14,30% a 14,59%** nos bytes recebidos. A cada exclusão, a revisão seguinte perdeu a cópia e precisou reler o livro. As duas páginas do extrato exigiram 14 consultas na variante de blocos e duas no formato individual. Nesse ensaio, o experimento permaneceu fora do host. O ensaio não estabelece redução na fatura.

## Reaproveitamento após exclusão e consultas do extrato

**Escopo do ensaio de 26/12.** A nova variante `blocks-optimized` existe apenas no emulador. Os experimentos anteriores permanecem como controles. Não há mudança de contrato, configuração no host ou conversão de dados. Para voltar ao controle, use os resultados de `blocks-commands` no mesmo ensaio.

### Cópia após exclusão

O servidor ainda relê o livro inteiro na transação de publicação. O recibo e a alteração financeira já estão confirmados quando a [preparação da próxima abertura](../../src/CompreiNoTopo.Infrastructure/Persistence/Firestore/FirestorePortfolioCommandReads.cs) começa. A API usa apenas o resultado da tentativa que concluiu a transação.

- Uma chamada `BatchGet` consulta a revisão e a referência física do bloco afetado. Quando o bloco desaparece há uma busca sem documento. A ausência só é válida se o lançamento era o último membro.
- Se o bloco permanece, a referência deve coincidir, o carimbo deve ser o da publicação e os lançamentos restantes devem coincidir integralmente com os irmãos verificados antes da exclusão. Preservar o ID físico mesmo quando o lançamento excluído tinha o maior ID do bloco.
- A cópia mantém a ordem e os carimbos dos blocos intactos. Só a posição afetada recebe o instantâneo novo ou é removida. A próxima abertura continua exigindo o mesmo titular, revisão, época e projeção. A validação do token antes de gravar continua obrigatória.
- Cancelamento, indisponibilidade, revisão concorrente ou divergência impedem o reaproveitamento. O comando confirmado não é reexecutado e o recibo continua disponível. A abertura sem cópia válida recarrega o livro. O limite de um segundo e o encerramento do trabalho antes da resposta permanecem.

### Consulta de dias completos

O [adaptador experimental](../../tests/CompreiNoTopo.Tests/Infrastructure/DailyBlocks.cs) usa o intervalo de datas já calculado pelo extrato. Quando o intervalo alcança o fim do dia, a consulta admite até a quantidade solicitada mais uma sentinela, no máximo 201 documentos. Os limites de data excluem os outros dias. Se a página termina no meio do dia, os lotes continuam pequenos para evitar uma leitura grande sem necessidade. A retomada no meio de um bloco ainda filtra os IDs já entregues. A revisão, o titular, as quantidades, a ordenação, a soma dos dias completos e a sentinela continuam sendo conferidos.

Nos [testes de operações](../../tests/CompreiNoTopo.Tests/Infrastructure/PortfolioBlockTests.cs), 67 dias com um lançamento por dia exigiram uma consulta por página. Antes da mudança, a primeira página exigia 13 consultas. A edição externa continuou invalidando a página. Os testes também conferem a remoção do maior ID, o desaparecimento físico do bloco, a identidade do token frente à leitura integral e a falha da leitura depois da confirmação.

### Medição isolada

Na distribuição agregada, a abertura após cada exclusão caiu de 546 para quatro documentos. As quatro confirmações consultaram oito documentos extras. O saldo foi de 2.160 documentos a menos nas 86 ações, de 13.371 para 11.211. A segunda mudança reduziu as consultas das duas páginas de 14 para duas com os mesmos 54 documentos, 50 linhas por página e totais idênticos. O [verificador comum](../../tools/check-optimized-blocks.cjs) confere por ação o custo da prova após exclusão, a abertura seguinte, os limites das consultas e a equivalência fiscal. Os resultados medem dados sintéticos locais. A [homologação dos índices](#homologação-dos-índices-em-26122026) complementa as contagens locais.

Na repetição com a distribuição agregada, a oitava estratégia atingiu **88,90% de redução de leituras** frente à referência pareada de 100.973 documentos. Frente aos comandos no formato individual, foram 49,71% menos documentos e 1,72% menos bytes lidos. Na carga congelada da E01, as quatro aberturas após exclusão pouparam 432 documentos. Descontadas oito leituras de confirmação, a carga passou de 2.915 para **2.491 documentos**. As consultas fiscais e as confirmações continuaram integrais nas duas cargas.

## Homologação dos índices em 26/12/2026

A coleta com o [teste de captura](../../tests/CompreiNoTopo.Tests/Infrastructure/PortfolioIndexAudit.cs) reproduziu os três formatos em dois perfis. A homologação usou um Firestore Standard temporário em `us-west2`, com gravações sintéticas e índices automáticos. O banco foi excluído e o inventário do projeto voltou a conter somente `(default)`. Nenhum índice, dado ou serviço de produção mudou.

| Perfil e formato | Documentos da carga | Consultas vazias | Buscas pontuais ausentes | Operações de leitura estimadas | Entradas de índice faturáveis | Gravações + exclusões |
|---|---:|---:|---:|---:|---:|---:|
| E01, referência | 158.933 | 278 | 103 | 159.314 | 0 | 32 + 4 |
| E01, individual | 34.894 | 230 | 87 | 35.211 | 0 | 32 + 4 |
| E01, blocos | 2.491 | 230 | 87 | 2.808 | 0 | 36 + 0 |
| Distribuição, referência | 100.973 | 278 | 103 | 101.354 | 0 | 32 + 4 |
| Distribuição, individual | 22.292 | 230 | 87 | 22.609 | 0 | 32 + 4 |
| Distribuição, blocos | 11.211 | 230 | 87 | 11.528 | 0 | 36 + 0 |

O [Query Explain](https://firebase.google.com/docs/firestore/query-explain-report-reference) executou 174 consultas distintas, em cada fase de exclusão relevante. Cada consulta preservou o filtro, a ordem, os limites, o cursor e o total obtido no emulador. Para cada cenário multiplicamos `readOperations` pela frequência, somamos os acertos e provisionamos uma leitura por ausência nas buscas diretas registradas pelo SDK. A cobrança das buscas pontuais é uma hipótese. As ações completas, leituras transacionais e tempos da API foram exercitados localmente. A análise remota mede consultas fora de transações.

O extrato usou `(date ASC, __name__ ASC)`. Nas duas páginas da distribuição com blocos, 48 entradas lidas sustentaram 48 documentos de consulta, além de seis leituras pontuais. As demais consultas usaram `(__name__ ASC)` em coleção ou grupo. Nenhuma exigiu índice composto adicional. O resultado vale para essas consultas e tamanhos. Índices continuam ocupando espaço e podem afetar a latência de escrita.

### Reprodução e limites

Com a solução Release compilada, Java 25, emulador 1.23.0 e o histograma agregado da E06, use um diretório privado vazio para o traço. Os testes do CI são offline. O comando sem banco apenas valida a entrada.

```powershell
./tools/verify-integration.ps1 -EmulatorJar $jar -Suite IndexAudit -DistributionFile $histograma -Output $pasta
python -I -B -m unittest discover -s tools/firestore -p test_measure_indexes.py -v
python -I -B tools/firestore/measure_indexes.py $pasta
python -I -B tools/firestore/measure_indexes.py $pasta --verify $relatorio
```

O [medidor](../../tools/firestore/measure_indexes.py) em modo remoto aceita somente um banco dedicado `cnt-e06-<12 hexadecimais>` no projeto de homologação da E06, com UID e região verificados. O projeto também contém o banco de produção. A autorização específica de 26/12 foi consumida. Para uma nova medição, definir o orçamento, criar um banco novo, confirmar identidade e isolamento, usar apenas o traço sintético local e passar `--database`, `--uid`, `--output` e credencial temporária no ambiente do processo (`E06_ACCESS_TOKEN`). Retirar a credencial ao terminar. Conferir nome, UID e etag antes de excluir exclusivamente o banco criado, inclusive após falha. Checar o inventário final. Nunca publicar token, documentos, histogramas pessoais ou traços brutos. A opção `--verify` usa só as métricas salvas e o traço local.

**Decisão de 26/12.** O formato individual ainda ultrapassa o teto de 31.786 documentos em 3.108. Os blocos atendem à meta nos dois perfis experimentais. Continuam fora do host até validar inclusão, limites por bytes, importação, cópia, recuperação e reversão. O menor número de leituras ainda não demonstra melhoria de p95 nem economia na fatura.
