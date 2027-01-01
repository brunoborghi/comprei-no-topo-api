# Tarefas: Organizar telas (API)

Ler `proposal.md` e `design.md` desta pasta. As tarefas do app estão na mudança de mesmo nome em `comprei-no-topo-app`; a Onda 0 de lá depende da tarefa 0.5 daqui. Antes de começar: `git fetch origin` e ramo novo a partir de `origin/main`.

Aceite comum: o bloco "Validação" de `design.md`.

## 0. Onda 0 · Regras (sozinha, um PR)

- [ ] 0.1 Testes de D4 em `tools/firestore/rules.test.cjs`, antes da regra: o teste novo e o acréscimo nos dois testes do maior perfil. Conferir que os casos "aceito" falham antes da regra.
- [ ] 0.2 D2: `isValidLayoutForm`, `isValidNavList` e `isValidLayout` em `tools/firestore/named.rules`.
- [ ] 0.3 D3: `hasOnly` do perfil, a verificação condicional, `create` e `update`.
- [ ] 0.4 Aceite comum.
- [ ] 0.5 D5, depois do PR integrado e com o pedido do titular: publicar as regras no banco nomeado e fazer a conferência do passo 5. Registrar data, hora e o resultado aqui.
- [ ] 0.6 Avisar na mudança do app que a tarefa 0.5 foi feita (a Onda 0 de lá fica liberada). Depois de o app atualizar `firestore-contract.json`: `openspec validate organizar-telas --strict` e arquivar.
