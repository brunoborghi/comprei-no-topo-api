# Virada do ano na coleta oficial

## Por quê

A coleta oficial (`sync-official`) de 01/01/2027 terminou com `cotahist/2027` e `cvm/2027` pendentes. A rotina pedia só o ano corrente, e B3 e CVM ainda não tinham publicado os arquivos de 2027 (`404`). Dois efeitos:

- A coleta ficaria em falha até os arquivos saírem, e o alerta deixaria de indicar problemas reais. O da CVM só nasce com os primeiros informes do ano.
- Os informes de dezembro chegam ao longo de janeiro no arquivo do ano anterior, que a rotina não lia mais.

## O que muda

- Sem anos no pedido, a rotina lê também o ano anterior: de janeiro a março na CVM e no PTAX, e em janeiro no COTAHIST, que é um arquivo grande.
- Um arquivo do ano corrente que responde `404` aparece em `partitions` como `not_published` e não vai para `pending`, até 09/01 no COTAHIST e até o fim de fevereiro na CVM. Depois disso volta a ser pendência.
- No mesmo prazo, um arquivo da CVM do ano corrente sem nenhum dos fundos pedidos aparece como `no_reports`. O do ano anterior, lido junto, continua obrigatório.
- O workflow deixa de enviar o ano quando ninguém o informa. A rotina decide.

## O que não muda

- Qualquer outra falha continua em `pending`: outro status HTTP, arquivo inválido, ano anterior ausente, ativo sem linhas no COTAHIST.
- Um pedido com anos explícitos lê só esses anos.
- Rotas, acesso e contrato do app.

## Custo

Em janeiro, cada coleta baixa dois COTAHIST em vez de um. Até março, dois arquivos da CVM, de cerca de 2 MB cada. Nenhuma leitura nova no Firestore além das gravações dos ativos que mudaram.

## Reversão

Reverter o PR e publicar o executor. Nenhum dado precisa ser desfeito.
