# 0003 · Firestore nomeado e sessão por titular

Para quem vai ler ou gravar dado de uma pessoa. Ao fim, você sabe por que há dois bancos e por que o titular nunca vem do pedido.

- **Estado:** em vigor
- **Data:** 2026-12-26
- **Origem:** [autoridade financeira](../arquitetura/autoridade-financeira.md) e [segurança](../arquitetura/seguranca.md)
- **Par no app:** decisão de mesmo número

## Contexto

O Firebase Auth e um banco nomeado nasceram com o protótipo, no projeto `manifest-camera-vlhpf`. A API nasceu em outro projeto, com o próprio banco. Por um tempo os dois guardaram dados financeiros, e o app conseguia gravar direto num deles. Duas origens para o mesmo saldo produzem dois saldos.

## Opções

1. **Unir os dois bancos,** somando o que havia em cada um.
2. **Uma autoridade por dado,** sem mover o que já estava certo: a carteira é da API; perfil, notas e alertas são do banco nomeado.
3. **Deixar o app gravar nos dois.** Era o que existia.

## Decisão

Opção 2, com a política `archive-legacy`: a carteira da API ficou como estava, e as coleções financeiras antigas do banco nomeado continuam lá, fechadas pelas regras.

O titular sai sempre do token validado. Um identificador de titular no pedido não dá acesso a nada: se vier e for diferente do token, a API recusa. O adaptador confere o dono de cada documento que lê.

## Consequências

- Nenhum cliente grava na carteira pelo SDK. As regras do banco da API recusam tudo.
- O app precisa abrir o banco nomeado explicitamente. O banco padrão daquele projeto não é usado.
- A API só entra no banco nomeado em pontos listados em [Dados](../arquitetura/dados.md#banco-nomeado). O IAM não limita por documento, então esse limite é do código.
- Uma leitura que mostra os dois lados custa duas consultas a projetos diferentes.
- Cache de carteira leva titular e revisão na chave, e a resposta sai com `private, no-store`.

Conferido em 2027-01-02.
