# Decisões

- **Fonte.** Yahoo, a que já responde por ativos dos EUA e cripto. A chamada é `/v7/finance/spark`, que aceita até 20 símbolos e devolve preço, hora do negócio, moeda e os últimos cinco fechamentos. Uma página da lista atual (11 dos EUA ou 6 de cripto) é um pedido. A cotação por símbolo de `/quotes` faria um pedido por linha.
- **Cópia.** Em memória, por símbolo, com os prazos que já existem: `market.quote.openSeconds` (300 s) com o mercado aberto e `market.quote.closedSeconds` (1.800 s) ou a abertura seguinte, o que vier antes, com ele fechado. Cripto está sempre aberto. Falha espera 120 s. Leitores simultâneos esperam o mesmo pedido.
- **Espera.** A lista aguarda os preços por até 6 s. Depois disso sai sem eles, e a leitura continua para a próxima consulta.
- **Data.** `asOf` é a hora do negócio. `validUntil` fica nulo: o app publicado descarta o preço depois da validade, e o último fechamento precisa continuar visível. Preço sem data ou em outra moeda não é mostrado.
- **Motivos.** `source_unavailable` quando a fonte falha ou demora e `not_covered` quando ela responde sem preço utilizável do símbolo. Um preço vencido não substitui a falha.
- **Custo.** Nenhum pedido à BRAPI. Ao Yahoo, no máximo um por mercado a cada prazo e por instância, e só com a tela aberta: até cerca de 115 por dia para os EUA e 288 para cripto, se a tela fosse consultada sem parar.
