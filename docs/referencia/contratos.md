# E01 · Referência da API e testes

Registro histórico da E01. A [E02](../arquitetura/seguranca.md) atualiza as permissões das três coletas, as regras do Firestore e a ativação em produção.

Base de produção observada em 26/12/2026 em Cloud Run, revisão `00060-z8n`. Caminhos e schemas publicados coincidiram com a revisão Git `fb66139`. Os projetos de implementação partem dessa revisão e de `d22897c` no Flutter. A matriz por ator, método, versão, alias e consumidor está em `openspec/changes/archive/2026-12-29-stage-2-01-contracts/contratos.csv` no app.

Os 83 pares método e rota mantêm as políticas. As 58 operações descritas pelo OpenAPI incluem o fiscal, os benchmarks e as sincronizações. Os seis corpos explicitados na E01 são carteira com risco, benchmarks, evidências gerenciais, fundamentos da carteira, fundamentos por ativo e resposta da sincronização de fundamentos. `no-policy` é a ausência de metadado declarativo. Os três acionamentos de sincronização conferem administrador ou segredo no handler. A substituição dessa credencial pertence à E02.

## Reproduzir

Requer SDK do global.json, Node 22, PowerShell 7, Java 25 e o Firestore Emulator 1.23.0. O script verifica o hash do executável e usa somente portas locais livres. Executar na raiz, com ambiente de teste sem credenciais de produção.

```powershell
node tools/architecture/check.cjs
npm ci --prefix tools/firestore --ignore-scripts --no-audit --no-fund
dotnet restore CompreiNoTopo.sln
dotnet build CompreiNoTopo.sln -c Release --no-restore
New-Item -ItemType Directory -Force artifacts/unit | Out-Null
$env:CONTRACT_CAPTURE = Join-Path $PWD 'artifacts/contracts.runtime.json'
$env:FINANCIAL_FIXTURE = Join-Path $PWD 'artifacts/financial.json'
dotnet test CompreiNoTopo.sln -c Release --no-build --filter 'Category!=Integration' --results-directory artifacts/unit --logger 'trx;LogFileName=unit.trx'
./tools/verify-integration.ps1 -EmulatorJar $jar
```

Definir `$jar` com o caminho do emulador. Na CI, `-Skip` e `-Suite Workload -Part 1|2` dividem os mesmos grupos entre jobs. Um cenário novo de Workload sem `Part` entra na segunda metade. As suítes Identity, Recovery, Operations, Layout (sete provas de [adoção e reversão](../arquitetura/leituras-da-carteira.md#adoção-e-reversão-por-titular)), Fiscal, Fundamentals e Workload produzem TRX separados. O grupo Rules emite TAP. Sem os pré-requisitos, xUnit informa a integração ignorada. O executor obrigatório rejeita ausência e contagem incompleta. Casos de recuperação física que encerram o processo, arquivos externos ou privados e fontes reais ficam fora do PR. O workload usa o repositório real, intercepta mensagens gRPC em memória e registra contagens agregadas em `artifacts/integration/workload.json`. A criação das carteiras e os ensaios dos limites não integram o denominador.

## Atualizar um contrato

Gerar a captura em arquivo separado, revisar as diferenças de rota, política, campos, nulabilidade, unidade, erros e compatibilidade. Não apontar a captura para o arquivo de referência. Depois de aprovada, a mesma captura deve constar em `tests/CompreiNoTopo.Tests/contracts.runtime.json` e em `tool/contracts/contracts.runtime.json` do Flutter, com SHA-256 de UTF-8 e finais LF nos dois arquivos `architecture/runtime.sha256`. O CI não atualiza as referências.

O comando `node tools/architecture/check.cjs --candidate` imprime o inventário de dependências. Comparar por ocorrência. Cada remoção deve sair também da lista acompanhada no mesmo PR. Nenhuma ocorrência nova é compensada por redução em outro arquivo. A análise textual complementa os testes estruturais.
