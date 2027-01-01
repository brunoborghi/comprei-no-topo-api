# Tarefas: Organizar telas (API)

Ler `proposal.md` e `design.md` desta pasta. As tarefas do app estão na mudança de mesmo nome em `comprei-no-topo-app`; a Onda 0 de lá depende da tarefa 0.5 daqui. Antes de começar: `git fetch origin` e ramo novo a partir de `origin/main`.

Aceite comum: o bloco "Validação" de `design.md`.

## 0. Onda 0 · Regras (sozinha, um PR)

- [x] 0.1 Testes de D4 em `tools/firestore/rules.test.cjs`, antes da regra: o teste novo e o acréscimo nos dois testes do maior perfil. Conferir que os casos "aceito" falham antes da regra.
- [x] 0.2 D2: `isValidLayoutForm`, `isValidNavList` e `isValidLayout` em `tools/firestore/named.rules`.
- [x] 0.3 D3: `hasOnly` do perfil, a verificação condicional, `create` e `update`.
- [x] 0.4 Aceite comum.
- [x] 0.5 D5, depois do PR integrado e com o pedido do titular: publicar as regras no banco nomeado e fazer a conferência do passo 5. Registrar data, hora e o resultado aqui.
  - Publicado em 01/01/2027 às 07:08 (Brasília), a partir de `main` `d1f936b`, só no banco nomeado. Ruleset novo `6c458583-48e0-487e-9b09-f6063bc5ba6d`; anterior, para retorno, `eb8bc3e2-0888-4d21-86cd-ecd9091cce1b`. A lista de acesso veio da release ativa, sem mudança. A diferença era só a desta mudança, e o conteúdo relido é igual à candidata.
  - Simulação no avaliador do Firebase, sem ler nem gravar dados e sem os testes de data, que o simulador não representa: atualizar o tema, gravar e apagar `{v: 1}` aceitos; `layout` sem `v` e outro titular recusados.
  - Passo 5, conta liberada no app real: o titular trocou o tema em 01/01/2027, e a troca continuou depois de recarregar. Depois, gravou e apagou o `layout` com a própria conta, sem erro (informado pelo titular em 01/01/2027).
- [x] 0.6 Avisar na mudança do app que a tarefa 0.5 foi feita (a Onda 0 de lá fica liberada). Depois de o app atualizar `firestore-contract.json`: `openspec validate organizar-telas --strict` e arquivar.
  - O aviso foi dado à execução do app pelas notas das sessões e pelo titular. Nenhum texto foi alterado na mudança do app. `firestore-contract.json` do app já tem `layout` em `main`. Arquivada em 01/01/2027.
