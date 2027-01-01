# Decisões

- **Fonte confirmada.** Para ativo da B3, BRAPI ou B3 respondeu. Para ativo dos EUA, o Yahoo respondeu. Histórico escolhido pelo administrador é confirmado. Vale também a resposta antiga: não há prazo, porque a falha de um dia não apaga o que já foi confirmado.
- **Ativo que não paga.** A BRAPI respondeu sem o ativo, o Yahoo respondeu e nenhuma das fontes tem provento em dinheiro. Não é falta.
- **Ativo fora da BRAPI e recusado pela B3.** É falta, com `not_covered`. O mesmo vale quando a BRAPI devolve lista vazia e só o Yahoo tem provento do ativo: para um fundo que ela não conhece, a resposta é essa lista. Sem resposta alguma, `source_unavailable`.
- **Arquivo de proventos.** Estar no arquivo não é falta. É falta o provento do arquivo que a fonte não confirma, na data de direito em que o ativo estava em carteira (`unconfirmed_distribution`).
- **Data de direito ausente.** Só há dúvida quando a quantidade mudou até cinco dias antes ou depois da data ex (`missing_record_date`). Com quantidade estável, o direito é o mesmo.
- **Período em carteira.** Ativo que nunca terminou um dia em carteira não conta, salvo se o extrato tem recebimento dele. Ativo vendido conta pelo período em que esteve.
- **Cripto e renda fixa.** Não têm provento de fonte externa e não contam.
- **Corte da lista.** Os totais são do histórico inteiro, e `rightsTotal` informa o corte. A renda de 12 meses do FIRE, que soma a lista enviada, fica incompleta só quando o corte alcança a janela.
- **Limite conhecido.** A falta de faixa anterior a dez anos, alcance da coleta, não é avaliada. Provento dos EUA sem data de pagamento continua como `missing_payment`.
- **Custo.** Nenhum pedido a mais a BRAPI, B3 ou Yahoo, e nenhuma leitura a mais no Firestore. Uma gravação por coleta oficial para cada ativo que a BRAPI não cobre ou omite.
