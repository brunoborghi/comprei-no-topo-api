# Primeiro dia

Para quem acabou de chegar e nunca rodou a API. Ao fim, você tem a API no ar na sua máquina, os testes passando e o primeiro PR com a CI verde.

Reserve cerca de uma hora. A maior parte é espera de download, build e testes.

## Pré-requisitos

| Ferramenta | Versão | Para que | Como conferir |
|---|---|---|---|
| Git e uma conta no GitHub com acesso ao repositório | | Clonar e abrir o PR | `git --version` |
| SDK do .NET | A de [`global.json`](../../global.json) | Build e testes | `dotnet --list-sdks` |
| Node | 22 | Verificadores e testes das regras | `node --version` |
| Python | 3.12 ou mais novo | Testes do deploy. O grupo `Authority` pede a 3.12 | `python --version` |
| Java | 25 | Emulador do Firestore | `java -version` |
| PowerShell | 7 | Roteiro das integrações | `pwsh --version` |

Java e PowerShell 7 só são usados no passo 6. Você pode começar sem eles. Nenhum passo pede credencial do Google Cloud.

Os comandos abaixo são de Bash e rodam na raiz do repositório. No Windows, o Git Bash serve.

## Passos

1. **Clone.**

   ```bash
   git clone https://github.com/brunoborghi/comprei-no-topo-api.git
   cd comprei-no-topo-api
   ```

2. **Rode os verificadores.** Levam segundos e mostram que o Node está certo:

   ```bash
   node tools/architecture/check.cjs
   node tools/docs/links_check.cjs
   ```

   O primeiro termina com `novas 0 removidas 0`. O segundo, com `nenhum problema`.

3. **Compile.** O primeiro build demora alguns minutos:

   ```bash
   dotnet restore CompreiNoTopo.sln
   dotnet build CompreiNoTopo.sln -c Release --no-restore
   ```

4. **Rode os testes de unidade.** Não usam rede nem banco, e levam alguns minutos:

   ```bash
   dotnet test CompreiNoTopo.sln -c Release --no-build --filter 'Category!=Integration'
   ```

5. **Suba a API** e abra o Scalar:

   ```bash
   export ASPNETCORE_ENVIRONMENT=Development
   export ALLOWED_EMAILS=pessoa@example.com
   dotnet run -c Release --no-build --project src/CompreiNoTopo.Api
   ```

   Em outro terminal, `curl http://localhost:5080/api/health` responde `"status":"ok"`. No navegador, abra `http://localhost:5080/scalar`. O aviso `Firestore ADC indisponível` é esperado. Pare com Ctrl+C. Para entrar com uma conta de verdade, siga [Rodar a API localmente](../guias/rodar.md).

6. **Rode um grupo de integração com o emulador.** Baixe o Firestore Emulator 1.23.0 pelo mesmo endereço que a CI usa. O roteiro confere o hash antes de executar:

   ```bash
   mkdir -p artifacts
   curl -fsSL https://storage.googleapis.com/firebase-preview-drop/emulator/cloud-firestore-emulator-v1.23.0.jar -o artifacts/firestore.jar
   npm ci --prefix tools/firestore --ignore-scripts --no-audit --no-fund
   pwsh tools/verify-integration.ps1 -EmulatorJar artifacts/firestore.jar -Suite Rules
   pwsh tools/verify-integration.ps1 -EmulatorJar artifacts/firestore.jar -Suite Fiscal
   ```

   `Rules` testa as regras do banco e `Fiscal`, a gravação pelo código da API. Sem `-Suite`, rodam todos. O script sobe e encerra o emulador sozinho.

7. **Faça uma mudança pequena.** Um bom primeiro PR é corrigir um trecho desta página que não funcionou para você:

   ```bash
   git switch -c docs/primeiro-dia
   # edite docs/comecar/primeiro-dia.md
   node tools/docs/links_check.cjs
   git commit -am "docs: corrige o primeiro dia"
   git push -u origin docs/primeiro-dia
   ```

8. **Abra o PR** para a `main` e preencha o modelo. Num PR só de documentação, a CI roda os verificadores e dispensa build e testes. Com código, roda tudo.

## Como conferir

- O check `CI (.NET 10 Build & Test)` do seu PR está verde.
- `git status` está limpo: `artifacts/`, `bin/` e `obj/` não entram no Git.

## Se algo der errado

| O que aparece | O que fazer |
|---|---|
| `Configure identidade, lista de acesso, chave OAuth e PUBLIC_API_ORIGIN HTTPS` | Falta `ASPNETCORE_ENVIRONMENT=Development` |
| `A compatible .NET SDK was not found` | Instale a versão de `global.json` |
| `Use o Firestore Emulator 1.23.0 verificado` | O arquivo é de outra versão ou veio incompleto. Baixe de novo |
| `Porta ... em uso` | Outro emulador está aberto. Feche-o e repita |
| Falha só na formatação | `dotnet format CompreiNoTopo.sln --no-restore` e confira o que mudou |

## Depois

Leia [Visão geral](../arquitetura/visao-geral.md), [Camadas](../arquitetura/camadas.md) e [AGENTS.md](../../AGENTS.md). Para a primeira mudança de código, siga [Criar um endpoint](../guias/novo-endpoint.md) e [Entregar uma mudança](../guias/entregar.md).

Conferido em 2027-01-02.
