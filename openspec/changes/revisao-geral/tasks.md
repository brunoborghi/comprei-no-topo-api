# Tarefas

Cinco ondas, com os mesmos números das ondas do app. O desenho está em `openspec/changes/revisao-geral/design.md` de `comprei-no-topo-app`; as seções citadas são de lá.

**Antes de começar:** `git fetch` e conferir a distância até `origin/main`.

**Regra de todas as ondas:** achado de segurança em aberto não entra em arquivo versionado, PR, issue nem mensagem de commit (seção 5 do desenho). Este repositório é público.

## Onda 0. Insumos e proteções de configuração

- **Arquivos:** `.gitignore`, `.github/dependabot.yml`, `.github/workflows/codeql.yml`, `.github/workflows/scorecard.yml`, `docs/revisao/2027-01/insumos.md`.

- [x] 0.1 `.gitignore`: `/.revisao/`.
- [x] 0.2 Rodar e gravar os números em `insumos.md`: gitleaks no histórico inteiro; `dotnet list package --vulnerable --include-transitive`; `dotnet list package --outdated`; build com os analisadores do SDK no nível recomendado, sem tratar aviso como erro, contando os avisos por regra; tamanho das exceções de `tools/architecture/`. Saída bruta do gitleaks em `.revisao/`.
- [x] 0.3 Se o gitleaks achar segredo: parar, avisar o titular fora do repositório e trocar o segredo antes de qualquer outra coisa.
- [x] 0.4 `.github/dependabot.yml` (NuGet, GitHub Actions e o npm de `tools/firestore`; semanal; agrupado), `codeql.yml` (C# e workflows; semanal e à mão) e `scorecard.yml`. Os três fora do PR.

## Onda 1. Auditoria (três sessões, só de leitura)

- **Arquivos:** `docs/revisao/2027-01/achados/B1.md`; `.revisao/B2.md` e `.revisao/B3.md` (fora do git).
- **Depende de:** onda 0.

- [x] 1.1 **B1. Arquitetura e código .NET.** Conferir: referências entre os quatro projetos contra a tabela de `AGENTS.md`; endpoint com consulta de banco ou cálculo; orquestrador fora de `Infrastructure/Jobs`; referência a Firestore no host fora de `ServiceCollectionExtensions.cs`; `.Result`, `.Wait()` e tarefa sem `await`; cancelamento propagado; tempo de vida na injeção (serviço de vida curta preso em um de vida longa); opções validadas na subida; exceção engolida; cliente HTTP fora da política comum de resiliência; cache sem tamanho declarado; nulabilidade suprimida com `!`; os avisos da onda 0. Mais os 30 maiores arquivos e os 30 métodos mais longos.
- [ ] 1.2 **B2. Segurança da API**, contra o OWASP ASVS e o API Security Top 10. Uma linha por rota do `openapi.yaml` do app: quem autentica, quem autoriza, de quem é o dado, o que valida. Conferir cada linha de `access.csv` contra a rota real. Olhar com atenção: autorização por titular em toda leitura e escrita; o fluxo OAuth com PKCE e o token HS256 (segredo, validade, público, revogação); o proxy de logos (destino, redirecionamento, tamanho, conteúdo); limite de requisições nas rotas de IA e de mercado; CORS; mensagens de erro e logs sem dado pessoal; o que vai e volta da IA.
- [ ] 1.3 **B3. Dados e infraestrutura.** Regras do Firestore contra `firestore-contract.json` do app, campo a campo; índices; papéis das identidades de execução e de deploy; segredos e quem os lê; configuração do Cloud Run (`--allow-unauthenticated`, entrada, simultaneidade, limites); as rotinas agendadas, o segredo delas e o que um PR de fora consegue disparar.
- [ ] 1.4 Nenhuma sessão altera código. Conferir com `git status`.

## Onda 2. Triagem

- [ ] 2.1 Entregar os achados à triagem do app (tarefas 2.1 a 2.5 de lá), que junta os dois repositórios e fala com o titular. Os lotes da API voltam em `docs/revisao/2027-01/lotes.md` daqui e em `.revisao/lotes-seguranca.md`.

## Onda 3. Correção (lotes em paralelo, por projeto)

- **Depende de:** onda 2.

- [ ] 3.1 Lotes de segurança (B2 e B3), críticos e altos primeiro. Mudança de regra do Firestore, de papel ou de configuração do Cloud Run é mostrada ao titular antes de aplicar.
- [ ] 3.2 Lotes de arquitetura e código (B1), um projeto por lote: Domain, Application, Infrastructure, Api.
- [ ] 3.3 Cada correção: teste que reproduz, correção, e o teste de fronteira ou a regra de `tools/architecture/check.cjs` quando o achado disser que dá.
- [ ] 3.4 Correção que mude rota, contrato ou regra do banco sai para uma mudança própria, com delta, e com a tarefa de atualizar `openspec/contracts/` do app.

**Todo lote termina com** `dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore`, a suíte de unidade e `./tools/verify-integration.ps1`, tudo verde.

## Onda 4. Verificadores permanentes (sozinha)

- **Arquivos:** `Directory.Build.props` (ou os `.csproj`), `.github/workflows/*.yml`, `tests/CompreiNoTopo.Tests/**/*BoundaryTests.cs`, `AGENTS.md`.
- **Depende de:** onda 3.

- [ ] 4.1 Nível dos analisadores: o que a onda 0 mediu e a onda 3 zerou passa a ser erro. Regra ainda com ocorrência fica como aviso, com a contagem anotada.
- [ ] 4.2 Testes de fronteira novos para as violações de B1 que passavam.
- [ ] 4.3 Actions por hash em todos os workflows, com o comentário da versão.
- [ ] 4.4 `AGENTS.md`: acrescentar o que a revisão mostrou que faltava na regra escrita.

## Onda 5. Fecho

- [ ] 5.1 Rodar de novo as ferramentas da onda 0 e entregar os números ao fecho do app (tarefa 5.1 de lá).
- [ ] 5.2 Passar para `docs/revisao/2027-01/` os achados de segurança já corrigidos e em produção.
- [ ] 5.3 `openspec validate --all --strict` e arquivar.
