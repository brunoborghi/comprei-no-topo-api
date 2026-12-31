# Comprei no Topo · instruções para a API

Leia [Como entregar uma mudança](CONTRIBUTING.md) antes de implementar. O mesmo aceite vale para pessoas e qualquer assistente. Vincule cenário, risco, prova e reversão no PR. O [plano de qualidade](openspec/changes/acelerar-esteira-e-padronizar-entregas/design.md) distingue os controles atuais das propostas.

Estas regras valem para alterações humanas e automatizadas. O produto ativo é a API .NET 10 com o cliente Flutter para Web, Android e iOS. O protótipo React/Node foi retirado do escopo. Preservar os dados existentes e a compatibilidade dos consumidores suportados. A [E10](docs/E10.md) encerrou o congelamento em 27/12/2026. Preserve os controles de aceite nas próximas entregas.

## Antes de editar

1. Localize o módulo, quem lê e quem grava os dados e qual revisão protege a operação. Consulte [contratos](docs/E01.md), [segurança](docs/E02.md) e a [matriz de acesso](src/CompreiNoTopo.Api/Security/access.csv).
2. Consulte a [especificação da API](openspec/project.md). Um comportamento novo ou alterado abre uma mudança em `openspec/changes/<nome>/` deste repositório. Se o app também muda, ele tem a própria mudança, com o mesmo nome.
3. Para um novo comportamento, escreva primeiro o teste de aceitação. Para uma correção, reproduza a falha. Liste os cenários que devem continuar funcionando.
4. Se o contrato mudar, revise método, alias, status, escopo, campos, unidade, moeda, nulabilidade e tratamento de indisponibilidade junto a `openspec/contracts/` do app, onde os contratos ficam. Nunca altere a captura para silenciar um teste.

## Como distribuir o código

| Local | Responsabilidade e limite |
|---|---|
| Domain | Regras financeiras puras. Forneça data, séries e moeda explicitamente. Sem relógio global, variáveis de ambiente, I/O ou bibliotecas de persistência |
| Application | Casos de uso por funcionalidade, portas, validação de revisão e resultados explícitos. Só referencia Domain. Não conhece o host ou o fornecedor de dados |
| Infrastructure | Implementações das portas, Firestore, fontes externas e outros adaptadores. Transação, paginação e tradução de erros ficam aqui |
| Api | Registra os serviços na composição. O endpoint valida o contrato, autoriza, chama o caso de uso e traduz o resultado HTTP. Não faça novas consultas de banco ou cálculos no endpoint |

Para adicionar uma consulta, ligue endpoint → caso de uso → porta de leitura → adaptador. Para uma escrita, faça a autorização antes do acesso, confronte a revisão esperada e persista a alteração e o recibo de forma atômica. Repetir a chave com outra carga deve falhar. Em perda da resposta, consulte o recibo. Propague cancelamento até os limites em que a operação pode ser interrompida com segurança.

Os orquestradores de coleta, manutenção e enriquecimento ficam em `Infrastructure/Jobs`. Mantenha em `Api/Extensions` somente composição e rotas. Restrinja a referência a Firestore no host a `ServiceCollectionExtensions.cs`. Use `await` para consumir tarefas, inclusive depois de `Task.WhenAll`. A referência de arquitetura deve continuar em `[]`.

## Segurança, desempenho e operação

- Grave no cache global com `Store` ou declare o tamanho na fábrica da entrada. Para novos clientes HTTP, use a política de resiliência comum com limite explícito e teste o tratamento de falha. Não repita uma escrita automaticamente.
- Preserve a verificação do destino de logos na conexão, a validação do conteúdo e os cabeçalhos defensivos. Preserve a sonda sem leituras do banco, o tratamento seguro de exceções e a confiança explícita em proxies.
- Execute `dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore` após a restauração. As suítes sem instrumentação e com emuladores são obrigatórias, mesmo com o relatório de cobertura.

- Classifique **todo método e alias** em `Security/access.csv`. Aplique a política correspondente no endpoint. Exceções públicas exigem classificação explícita e teste. Sempre obtenha o titular do principal validado e confronte o recurso no adaptador. Não aceite UID do corpo como autoridade.
- Invista em testes de conta alheia, credencial expirada, escopo errado, revogação e indisponibilidade. Identidades de tarefas, deploy, migração e investidores têm finalidades separadas. Nunca versione chaves ou e-mails de acesso. Registre rota, decisão e correlação sem tokens, documentos ou valores financeiros.
- Mantenha um escritor financeiro por titular. Dados compartilhados de mercado não carregam estado privado. Cache privado exige titular e revisão. Diferencie zero, dado ausente e estimativa. Preserve a precisão definida no contrato.
- Para cada leitura nova, registre frequência, páginas, índices, quantidade de documentos, bytes e execução após a resposta. Consultas sem limite, repetição de comandos financeiros e tarefas em duplicidade bloqueiam a entrega.
- Não ampliar referências antigas proibidas. Ao remover uma ocorrência, retire somente essa linha do inventário. A comparação é feita por ocorrência. Não regenere a referência inteira para aprovar a mudança.

## Antes do aceite

Execute `node tools/architecture/check.cjs`, build Release, testes unitários e integrações obrigatórias conforme [E01](docs/E01.md). Para Rules, instale as dependências de teste conforme [E02](docs/E02.md). Verifique o contrato conjunto e a paridade dos cálculos. Inclua na revisão os resultados reais, limitações e como reverter os efeitos em dados. Falha, teste obrigatório ignorado ou alteração de política sem revisão impedem o aceite.
