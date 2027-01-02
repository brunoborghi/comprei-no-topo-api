# E10 · Aceite e manutenção da API

Em 27/12/2026 o aceite integrado da API `d0c5f9a` com o Flutter `1c6a58f` liberou a evolução funcional. O hardening desta revisão é posterior ao aceite. A publicação de produção continua separada da aprovação do PR.

## Referência operacional

- A homologação da E08 manteve o Firestore otimizado. A E09 converteu 1.095 movimentações em 542 blocos. A conferência após o último ciclo confirmou 39 posições, sete exercícios, seis páginas e quatro recibos. O livro e suas projeções coincidiram com a referência. Nenhum identificador de investidor nem cópia dos dados acompanha este documento.
- O [fluxo da B3](https://github.com/brunoborghi/comprei-no-topo-api/actions/runs/52114452100) concluiu sem retenção. Após falha de transporte no Tesouro, a [reexecução de fundamentos](https://github.com/brunoborghi/comprei-no-topo-api/actions/runs/52127482864) concluiu as 39 posições. A [coleta oficial](https://github.com/brunoborghi/comprei-no-topo-api/actions/runs/52127742920) verificou 20 ativos no COTAHIST, 20 em proventos, sete na CVM e 108 meses de PTAX, sem partições pendentes.
- Em incidente, preserve os recibos e a revisão do livro. Para reverter o binário, use uma revisão compatível com blocos. A reversão de dados exige o procedimento de [adoção e reversão por titular](leituras-da-carteira.md#adoção-e-reversão-por-titular) com gravações suspensas, cópia recuperável e reconciliação. Ver também [controle das rotinas](rotinas.md).

## Controles posteriores ao aceite

| Área | Condição para manter |
|---|---|
| Host | O cache compartilhado admite 512 unidades, uma por entrada. O cache da carteira mantém orçamento próprio em bytes. Revisar tamanho de payload e prazo de expiração em cada fonte |
| Rede | Onze clientes nomeados e um tipado aplicam limites de tempo por destino e no máximo uma repetição transitória para GET, HEAD ou OPTIONS. Chamadas de escrita não são repetidas |
| Encaminhamento | Confiar em um salto de `X-Forwarded-For` e `X-Forwarded-Proto`. Confiar apenas em `127.0.0.1`, `::1` e pares medidos e revisados explicitamente. Seguir a [verificação anterior à promoção](#verificação-anterior-à-promoção) para a API e o executor separadamente |
| HTTP | `/api/health` testa o processo e preserva o JSON v1 sem resolver o Firestore. Exceções não tratadas geram Problem Details com `traceId`. A identificação do erro no cliente não contém mensagem da exceção nem pilha |
| Logos | Destinos HTTPS permitidos, porta padrão, redirecionamento desativado, validação de endereço na conexão, verificação de assinatura e SVG restrito. Manter `nosniff` e `sandbox` |
| Mercado | Sem caminho temporário padrão para dados legados. As portas em Application isolam o host dos oito orquestradores em Infrastructure. Os casos de uso de carteira estão em arquivos por operação. Os serviços de mercado e o motor de rentabilidade usam partes da mesma classe por responsabilidade |
| SDK | A CI usa 10.0.405. `latestPatch` permite correções de patch da mesma faixa do SDK 10.0.4xx, sem avançar para outra faixa ou prévia |

## Conferência da revisão sem tráfego

O [primeiro deploy do PR 58](https://github.com/brunoborghi/comprei-no-topo-api/actions/runs/52138835237) passou nas integrações, mas o Cloud Run recusou a etiqueta antes da criação da revisão. Para este serviço, a soma do nome e da etiqueta da [URL de teste](https://docs.cloud.google.com/run/docs/triggering/https-request) excedeu o limite de 46 caracteres informado pelo Cloud Run. O tráfego permaneceu na revisão anterior.

Usar o próprio sufixo `gh-<execução>-<tentativa>` como etiqueta. Para o caso que falhou, a soma cai de 54 para 44. O script confere o limite antes da primeira chamada ao Cloud Run. A prova da revisão continua obrigatória antes e depois da promoção. Em caso de falha, conferir a distribuição e a remoção da etiqueta antes de repetir a tentativa.

## Validação reproduzível

```powershell
node tools/architecture/check.cjs
dotnet build CompreiNoTopo.sln -c Release
dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore
dotnet test CompreiNoTopo.sln -c Release --no-build
dotnet test CompreiNoTopo.sln -c Release --no-build --filter 'Category!=Integration'
./tools/verify-integration.ps1 -EmulatorJar $jar
```

Use o JAR 1.23.0 conferido pelo script. O comando sem filtro sinaliza como ignorados os testes dependentes de ambiente. Uma única variável de endereço não atende às portas incompatíveis das suítes. A CI separa as execuções, exige todos os casos de cada grupo e publica os relatórios. Os ensaios dependentes de arquivos históricos ou de rede externa são opcionais e devem ser identificados separadamente.

A coleta Cobertura é uma execução à parte, fora do PR: o workflow `coverage.yml` roda uma vez por dia na `main` e sob demanda, e publica o artefato `api-coverage-<sha>`. A suíte integral sem instrumentação, no PR, verifica os limites de IL de Domain e dos dados de release. A instrumentação introduz referências de ambiente e arquivo, por isso somente a coleta de cobertura exclui as duas classes de inspeção. O contrato capturado em execução precisa coincidir com o snapshot revisado nos dois projetos.

## Verificação anterior à promoção

O [Cloud Run termina TLS](https://docs.cloud.google.com/run/docs/container-contract) antes do contêiner. O [campo remoteIp do Cloud Logging](https://docs.cloud.google.com/logging/docs/reference/v2/rest/v2/LogEntry) descreve o cliente da requisição. O endereço do socket recebido pelo contêiner deve ser medido antes do middleware. DNS do serviço, faixas públicas do Google, cabeçalhos enviados pelo cliente e endereços de saída não comprovam o par. A [política do ASP.NET Core](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/proxy-load-balancer?view=aspnetcore-10.0) fica limitada a um salto de For e Proto. Host não é encaminhado.

1. Medir o endereço imediato em ambiente isolado compatível. Confirmar por serviço e geração. Usar apenas IPs individuais revisados. Manter o encaminhamento global desativado. Não incluir uma sub-rede inteira por conta de uma amostra.
2. Para a API, a variável de repositório `CLOUD_RUN_API_KNOWN_PROXIES` alimenta `Proxy__KnownProxies` na revisão. Aceita IPs separados por vírgula. A ausência de valor mantém apenas loopback. O deploy descarta a lista antiga e os interruptores globais de encaminhamento. O manifesto do executor recebe sua própria lista via `render_worker.py --known-proxies`, sem herdar a da API.
3. Na revisão candidata sem tráfego, enviar GET HTTPS para `/api/v1/health` na API ou `/api/health` no executor privado, com `X-Cnt-Proxy-Probe: 1`. No executor, usar invocação IAM com a audiência do serviço. Não enviar cabeçalhos de encaminhamento manualmente. Exigir 200 sem redirecionamento e `X-Cnt-Proxy-Verified: 1`. A resposta de prova só existe quando o par original é conhecido, o esquema passou de HTTP para HTTPS, o último endereço foi aplicado e o Host permaneceu intacto. Nenhum IP é devolvido. O JSON de saúde permanece igual.
4. O workflow HTTP falha antes de encaminhar tráfego se faltar a prova. Repete a verificação após a promoção e restaura a revisão anterior se houver falha. A sonda de reversão aceita a saúde da versão anterior à implementação desta prova. A etiqueta temporária da candidata é removida. O executor tem publicação independente. Antes de alterar seu tráfego, conferir também acesso anônimo negado, identidade de execução, imagem e reservas.
5. Se faltar a prova, manter a revisão anterior e revisar a medição e os cabeçalhos efetivamente entregues. Não habilitar confiança irrestrita como contingência.

## Reconciliação de testes de aceite

O inventário bruto preserva o resultado real de cada execução. Em uma árvore limpa, usar o mesmo binário Release e destinos de saída novos. Rodar sem opções de teste no ambiente para a descoberta. Não publicar XML privado como artefato ou no Git.

```powershell
dotnet test CompreiNoTopo.sln -c Release --no-build --logger 'trx;LogFileName=discovery.trx' --results-directory artifacts/discovery
dotnet test CompreiNoTopo.sln -c Release --no-build --filter 'Category!=Integration' --logger 'trx;LogFileName=unit.trx' --results-directory artifacts/unit
./tools/verify-integration.ps1 -EmulatorJar $jar -Output artifacts/integration
$env:PHYSICAL_24='1'
try { ./tools/verify-integration.ps1 -EmulatorJar $jar -Suite Recovery -Output artifacts/physical }
finally { Remove-Item Env:PHYSICAL_24 }
```

Completar os seis ensaios abaixo com TRX individuais em diretórios locais protegidos. Não reutilizar um banco real. Para cada caso com porta, iniciar e encerrar um Firestore Emulator novo, limitado a `127.0.0.1`. O invocador confere o hash do JAR em `tools/verify-integration.ps1`.

| Caso | Pré-requisito |
|---|---|
| Distribution e IndexAudit | Duas execuções do script com `-Suite` e `-DistributionFile` apontando para o histograma agregado E06 |
| LiveBulletinsSurviveColdStartAndFailedRefresh | Porta 18647, `TEST_BDI_LIVE=1`, acesso aos boletins públicos |
| LocalFirestoreOnly | Porta 18581, `COVERAGE_REPORT` em diretório temporário após a liberação da porta pela carga |
| VerifyPublicArchivesWhenProvided | `OFFICIAL_FIXTURES` com as capturas oficiais da data de referência, os JSON de eventos e as páginas de comparação |
| InvestorHistoryReplay.LocalOnly | Emulador em 18614 e servidor local em 18615. `INV14_EXPORT` aponta para as cópias dos CSV de movimentações, posições, proventos e proventos mensais. `INV14_BUILD` recebe cópia de `market14`, `inv14-import.json` e `inv14-recebidos.json`. Usar diretório descartável, com `INV14_UI=0` e sem credenciais de produção. Descartar as cópias e os resultados privados após a conferência |

Para os métodos individuais, usar `dotnet test CompreiNoTopo.sln -c Release --no-build --filter "FullyQualifiedName~$metodo" --results-directory $local --logger "trx;LogFileName=$nome.trx"`. O vetor `$extras` abaixo contém os seis caminhos TRX. O comparador exige todas as assinaturas e os 18 cursores que comprovam o encerramento real do processo auxiliar. As teorias se expandem em casos no ambiente habilitado. Não somar as contagens das reexecuções ao total descoberto.

```powershell
./tools/verify-acceptance.ps1 -Discovery artifacts/discovery/discovery.trx -Unit artifacts/unit/unit.trx -Integration artifacts/integration -Physical artifacts/physical/Recovery.trx -Extra $extras
```
