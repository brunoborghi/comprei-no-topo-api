# Verificadores

Para quem viu a CI reprovar ou vai rodar as conferências antes do push. Ao fim, você sabe o que cada verificador recusa e como rodá-lo.

O passo a passo completo está em [Testar a API](../guias/testar.md). Os comandos rodam na raiz do repositório.

## Na CI de todo PR

Rodam também quando o PR só muda documentação.

| Verificador | O que recusa | Comando |
|---|---|---|
| Arquitetura | Camada que enxerga a de fora, cache sem tamanho, cliente HTTP sem resiliência, captura do contrato sem hash revisado. Ver [Camadas](../arquitetura/camadas.md#quem-garante) | `node tools/architecture/check.cjs` |
| Links da documentação | Link relativo para arquivo ou título que não existe | `node tools/docs/links_check.cjs` |
| Teste do verificador de links | Regressão no próprio verificador | `node --test tools/docs/links_check.test.cjs` |
| Testes da esteira | Erro na seleção de caminhos, no reaproveitamento da CI e no aviso de `main` quebrada | `node --test tools/ci/reuse-verification.test.cjs tools/ci/main-alert.test.cjs tools/ci/changed.test.cjs` |
| Testes do deploy | Configuração, tráfego, invocação e manifesto do executor fora do esperado | `python3 -m unittest discover -s tools/deploy -v` |
| Custo do Firestore | Regressão na ferramenta que mede índices | `python3 -I -B -m unittest discover -s tools/firestore -p test_measure_indexes.py -v` |
| Fonte retirada | Menção a uma fonte que saiu do produto, em documento, workflow ou nome de arquivo | Passo `Keep the removed source out of the documents` de `ci-pr.yml` |

## Na CI quando há código

| Verificador | O que recusa | Comando |
|---|---|---|
| Formatação | Código fora do padrão | `dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore` |
| Build Release | Erro de compilação | `dotnet build CompreiNoTopo.sln -c Release --no-restore` |
| Testes de unidade | Falha, ou teste ignorado | `dotnet test CompreiNoTopo.sln -c Release --no-build --filter 'Category!=Integration'` |
| Captura do contrato | Diferença entre o que a API serve e `contracts.runtime.json` | Ver [Contratos](contratos.md#reproduzir) |
| Integrações | Falha ou contagem menor que a mínima em cada grupo | `./tools/verify-integration.ps1 -EmulatorJar $jar` |

Os grupos de `verify-integration.ps1`:

| Grupo | O que prova |
|---|---|
| `Layout` | Formato físico do extrato, adoção e reversão por titular |
| `Rules` | Regras dos dois bancos do Firestore, por `tools/firestore/rules.test.cjs` |
| `Identity` | Recibos de tarefa e de sessão |
| `Recovery` | Zerar, copiar e restaurar |
| `Operations` | Revisão, recibo e disputa entre comandos |
| `Fiscal` | Versão dos ajustes fiscais |
| `Fundamentals` | Rotinas, reservas e indicadores |
| `Workload` | Contagem de leituras do Firestore por cenário |
| `Authority` | Ferramenta de corte entre os dois bancos, por `tools/authority/test_*.py` e `emulator_test.py`. Pede Python 3.12 |

`Distribution` e `IndexAudit` são opcionais e pedem um histograma local. Não rodam na CI.

O check obrigatório `CI (.NET 10 Build & Test)` junta tudo. Ele exige os quatro grupos de integração e compara os cenários do `Workload`.

## Só sob demanda ou por agenda

| Verificador | Para que serve |
|---|---|
| `tools/verify-acceptance.ps1` | Reconcilia os relatórios de todas as suítes de um aceite. Ver [Aceite e manutenção](../arquitetura/aceite-e-manutencao.md#reconciliação-de-testes-de-aceite) |
| `tools/compare-portfolio-reads.cjs`, `tools/compare-portfolio-distribution.cjs`, `tools/check-optimized-blocks.cjs` | Comparam medições de leitura da carteira. Ver [Leituras da carteira](../arquitetura/leituras-da-carteira.md) |
| `tools/BdiHistory/test_bdi.py`, `verify.py`, `audit.py` | Conferem a carga histórica do boletim da B3. Ver o [README da ferramenta](../../tools/BdiHistory/README.md) |
| Cobertura, CodeQL e Scorecard | Ver [Rotinas agendadas](rotinas-agendadas.md#qualidade-e-segurança) |
| `openspec validate --all --strict` | Forma das especificações e mudanças. Não roda na CI daqui |

## Ferramentas que não verificam

Estão em `tools/`, mas publicam, geram ou medem: `deploy/cloud_run.py`, `deploy/render_worker.py`, `firestore/render.cjs`, `firestore/measure_indexes.py`, `LedgerLayout`, `authority/firestore_cutover.py` e os demais scripts de `BdiHistory`. Os comandos da CI em `tools/ci` também decidem caminho: `changed.cjs` escolhe o que roda, `reuse-verification.cjs` dispensa a repetição no deploy e `main-alert.cjs` abre e fecha a issue `main-quebrada`.

Conferido em 2027-01-02.
