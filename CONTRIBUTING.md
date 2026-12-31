# Como entregar uma mudança em .NET 10

Vale para quem desenvolve, revisa ou gera código com qualquer assistente. Leia [AGENTS.md](AGENTS.md) e [o projeto OpenSpec](openspec/project.md). A CI executa as verificações objetivas. O autor apresenta as evidências que dependem de julgamento ou ambiente externo.

## Antes de mexer no código

1. Identifique a capacidade, o dono da escrita e os consumidores. Para alterar comportamento, registre proposta, cenários de sucesso e falha e tarefas em `openspec/changes/<nome>`. Para correção, mostre um teste falhando pelo motivo certo. Use o mesmo nome nos dois repositórios se a entrega for conjunta.
2. Descreva o dado sensível, quem pode vê-lo, como o sistema nega o acesso, o custo em chamadas e a reversão. Mantenha mudanças pequenas, com uma responsabilidade por unidade e nomes do domínio. Preserve o comportamento ao extrair código. Remova duplicação e código morto, trate falhas explicitamente e evite abstrações sem consumidor.
3. Revise a [matriz de acesso](src/CompreiNoTopo.Api/Security/access.csv) e as [regras de segurança](docs/E02.md). Inclua método, alias, política, titular e erro seguro. Conte leituras, páginas e bytes. A autorização precede qualquer consulta privada.

## Evidência por impacto

| Mudou | Prova exigida na revisão |
|---|---|
| Camadas | Domínio puro sem relógio implícito. Application depende de Domain. Adaptadores em Infrastructure. Endpoint autoriza, delega e traduz. Cliente externo com limites e cancelamento |
| Identidade e escrita | Testes de titular diferente, escopo errado, token expirado, revogação e falha de autorização. Conferir revisão, recibo atômico, repetição e conflito de chave. Isolar cache, titular e revisão |
| Contrato e cálculo | Conferir captura de execução nos dois lados, versão, aliases, unidades, moeda, período, precisão e nulos. Usar oráculo independente e exemplos sintéticos. O app mantém OpenAPI e contrato Firestore |
| Persistência e operação | Medir páginas, índices e custo com emulador, demonstrar recuperação e reversão. Preservar identidade dedicada, WIF, sondas e promoção por revisão |
| CI ou controles | Testar falha e caminho válido. Não elevar referência, desativar regra, ignorar teste, esconder aviso ou substituir imagem para obter aprovação. Mudança de política exige justificativa, risco, prova alternativa e revisão explícita |

Nenhum token, chave, dado de conta, documento ou valor privado em repositório, log, imagem ou artefato. A checagem do índice procura nomes sensíveis e blocos de chave privada. Ela não detecta toda forma de segredo. Revise o diff e o conteúdo dos relatórios.

## Validação

Feedback local rápido na raiz, com Node 22, OpenSpec 2.4.1. Para o teste de arquivos sensíveis, prepare no índice apenas os arquivos que pretende entregar.

```sh
openspec validate --all --strict
node tools/architecture/check.cjs
node --test tools/ci/*.test.cjs
dotnet restore CompreiNoTopo.sln
dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore
dotnet build CompreiNoTopo.sln -c Release --no-restore -warnaserror
dotnet test CompreiNoTopo.sln -c Release --no-build --filter 'Category!=Integration'
```

Para aceite, siga [E01](docs/E01.md) e [E10](docs/E10.md), incluindo emuladores e paridade com o Flutter. O [workflow](.github/workflows/ci-pr.yml) define o conjunto completo. Todo PR passa por ele, inclusive documentação. A publicação depende de código idêntico ao PR atualizado com CI aprovada ou de uma nova CI completa. Nunca execute deploy para testar um PR.

No PR, associe cenário → teste → resultado e indique revisão, ambiente e limites. Use aprovado, falhou, não executado ou não aplicável com motivo. Só encerre a mudança após reconciliar as tarefas e atualizar a spec vigente.
