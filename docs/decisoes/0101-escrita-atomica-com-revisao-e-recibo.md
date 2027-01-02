# 0101 · Escrita atômica com revisão e recibo

Para quem vai criar ou mudar um comando que grava na carteira. Ao fim, você sabe por que todo comando confere uma revisão e deixa um recibo.

- **Estado:** em vigor. A exigência dos cabeçalhos em todos os comandos depende de `Portfolio__RequireVersionedCommands`, ligada em produção (conferida no Cloud Run em 02/01/2027)
- **Data:** 2026-12-26
- **Origem:** [portas, revisões e recibos](../arquitetura/portas.md)

## Contexto

O mesmo titular usa o app em mais de um aparelho. A rede do celular cai depois do envio e antes da resposta. Sem proteção, acontecem três coisas: uma compra lançada duas vezes, uma alteração que apaga outra e um total que não bate com os lançamentos.

## Opções

1. **Última gravação vence.** Simples, e perde dados sem avisar.
2. **Trava por titular enquanto a pessoa edita.** Evita o conflito, mas prende a carteira se o aparelho some.
3. **Conferência otimista:** o comando diz qual revisão conhece e traz uma chave. A API confere tudo na transação e guarda um recibo.

Os documentos descrevem a opção 3 e o estado anterior, próximo da 1. A 2 não foi registrada.

## Decisão

Opção 3. Lançamento, revisão, projeção e recibo são gravados numa transação só. Dado externo é buscado antes dela.

## Consequências

- Repetir o mesmo pedido é seguro: volta o recibo original.
- Um pedido feito sobre uma carteira antiga recebe 409, e o app precisa reler antes de insistir.
- O recibo vale sete dias. Depois disso a consulta responde 410.
- Cada gravação relê o livro dentro da transação. É mais leitura do Firestore em troca de não perder dado.
- Uma repetição automática na infraestrutura é proibida para escrita. Quem repete é o cliente, com a mesma chave.
- Um único ponto do código abre transação, `ContendedTransactions.cs`, e o verificador de arquitetura recusa outro.

Conferido em 2027-01-02.
