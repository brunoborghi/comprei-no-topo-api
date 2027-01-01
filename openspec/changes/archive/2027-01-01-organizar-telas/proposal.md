# Proposta: Organizar telas (API)

Par da mudança de mesmo nome em `comprei-no-topo-app`, que traz o estudo (`referencias.md`), as decisões do titular de 01/01/2027 e o desenho do recurso. Aqui fica só o que a API cumpre.

## Por quê

O app vai deixar o investidor organizar as telas (mover, ocultar e mudar a largura de blocos; ordem de abas, indicadores, colunas e navegação) e guardar essa organização na conta, para ela acompanhar a pessoa entre aparelhos. O lugar é o perfil `/users/{uid}` do banco nomeado, gravado pelo SDK como as demais preferências.

Hoje as regras recusam a gravação: `isValidUserProfile` lista os campos aceitos com `hasOnly`, e a regra de `update` lista os que podem mudar. Um campo novo é negado até as regras mudarem.

## O que muda

1. `tools/firestore/named.rules`: o perfil aceita o campo opcional `layout`, validado na forma, e a atualização pode alterá-lo.
2. `tools/firestore/rules.test.cjs`: testes do campo, do isolamento entre titulares e do limite de expressões na maior gravação.
3. Publicação das regras no banco nomeado, antes de a Onda 0 do app ir para produção.

## O que não muda

- Nenhuma rota HTTP, nenhum código .NET, nenhum cálculo e nenhum índice. O servidor não lê o campo.
- `api.rules` (banco da API) continua negando o SDK.
- Criação do perfil: `layout` não entra na criação, como `journey` e `cerradoNotes`.
- Perfis sem o campo e versões antigas do app continuam válidos.
- `openapi.yaml` e `firestore-contract.json` ficam no app e são atualizados lá (tarefa 0.2 do app).

## Dependências

- Nenhuma de outra mudança da API. A Onda 0 do app depende desta publicada.

## Riscos

| Risco | Como tratamos |
|---|---|
| Passar do limite de 1000 expressões por pedido | Validação de custo fixo, sem percorrer superfícies, e só quando `layout` muda. Teste com o maior perfil permitido |
| As regras não conseguem validar o interior de cada superfície | Não há laço nas regras nem como ler a chave alterada de um mapa de chaves livres. Validam-se a forma, a quantidade e o formato das chaves. O conteúdo é do próprio titular, só ele lê, e o app trata o que não entende como ausente. O teto é o do documento do Firestore (1 MiB), como já ocorre em `cerradoNotes` |
| Regras publicadas diferentes de `main` | Mesmo procedimento de `docs/E02.md`: renderizar com a lista do deploy e comparar a release ativa com a candidata |
