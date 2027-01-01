# Delta: investor-insights

## ADDED Requirements

### Requirement: Entrada da IA sem dados sensíveis
As rotas de `investor-insights` SHALL aceitar do cliente só tipos de uma lista fechada, tickers válidos, nomes de classe e de setor, percentuais, contagens e datas, e SHALL descartar em silêncio o que estiver fora disso. O pedido ao modelo SHALL NOT conter valor em reais, saldo, quantidade nem identificador do titular. O conteúdo vindo do cliente SHALL ir ao modelo como dado, com a instrução de não seguir ordens contidas nele.

#### Scenario: Achado de tipo desconhecido
- **WHEN** o pedido da carta traz um achado com tipo fora da lista
- **THEN** esse achado não vai ao modelo
- **AND** os demais são processados

#### Scenario: Métrica fora da lista
- **GIVEN** um achado de peso com uma métrica de nome desconhecido
- **WHEN** o pedido é saneado
- **THEN** só as métricas conhecidas do tipo seguem

#### Scenario: Texto com instrução
- **GIVEN** uma tese cujo texto pede para ignorar as regras
- **WHEN** a tese é conferida
- **THEN** o motivo devolvido segue as regras de conferência do texto, ou é descartado

### Requirement: Carta da semana por titular
A API SHALL guardar no máximo uma carta por titular por semana ISO, no fuso de Brasília, e SHALL devolver a carta guardada a qualquer pedido do mesmo titular na mesma semana, sem chamar o modelo. Cada item da carta SHALL apontar para um achado enviado no pedido. Sem achado válido e sem resumo da Travessia, a API SHALL responder que não há o que dizer, sem chamar o modelo. A API SHALL manter as 26 cartas mais recentes.

#### Scenario: Primeira carta da semana
- **GIVEN** um titular sem carta na semana e três achados válidos
- **WHEN** a carta é pedida
- **THEN** a API gera, confere, guarda e devolve a carta, marcada como nova

#### Scenario: Segundo pedido na semana
- **GIVEN** a carta da semana guardada
- **WHEN** o mesmo titular a pede de outro aparelho
- **THEN** a mesma carta é devolvida, marcada como guardada
- **AND** o modelo não é chamado

#### Scenario: Dois pedidos ao mesmo tempo
- **WHEN** dois pedidos do mesmo titular geram a carta da mesma semana em paralelo
- **THEN** só uma carta é guardada
- **AND** os dois pedidos devolvem a carta guardada

#### Scenario: Item com achado desconhecido
- **GIVEN** uma resposta do modelo com um item que aponta para um identificador não enviado
- **WHEN** a carta é conferida
- **THEN** o item é retirado
- **AND** a carta é guardada com os itens válidos

#### Scenario: Nenhum item válido
- **WHEN** todos os itens da resposta são reprovados
- **THEN** a API responde `502`
- **AND** nenhuma carta é guardada

#### Scenario: Virada da semana
- **GIVEN** um pedido às 23h50 de domingo e outro à 0h10 de segunda, horário de Brasília
- **WHEN** as cartas são identificadas
- **THEN** elas pertencem a semanas diferentes

#### Scenario: Nada a dizer
- **WHEN** a carta é pedida sem achado válido e sem resumo da Travessia
- **THEN** a resposta informa `nothing_to_say`
- **AND** o teto do dia não é gasto

### Requirement: Explicação guardada por pergunta e revisão
A API SHALL gerar a explicação de uma pergunta de uma lista fechada a partir dos fatos fechados dessa pergunta, e SHALL guardá-la por titular, pergunta e revisão da carteira. Um pedido com a mesma revisão SHALL receber a explicação guardada. Um pedido com revisão diferente da atual do titular SHALL ser recusado com `409`.

#### Scenario: Mesma revisão
- **GIVEN** uma explicação guardada para a revisão atual
- **WHEN** a mesma pergunta é pedida de novo
- **THEN** a explicação guardada é devolvida, sem chamada ao modelo

#### Scenario: Carteira mudou
- **GIVEN** uma explicação guardada para a revisão anterior
- **WHEN** a pergunta é pedida com a revisão atual
- **THEN** uma explicação nova é gerada e substitui a anterior

#### Scenario: Revisão desatualizada
- **WHEN** o pedido traz uma revisão diferente da atual do titular
- **THEN** a API responde `409` com `reason` igual a `stale_revision`

#### Scenario: Pergunta fora da lista
- **WHEN** o pedido traz uma pergunta desconhecida
- **THEN** a API responde `422`, sem chamar o modelo

### Requirement: Tese por ativo
A API SHALL guardar uma tese por titular e por ativo, com texto de 1 a 240 caracteres e versão, até 60 teses por titular. A edição SHALL exigir a versão em que se baseou. Mudar o texto SHALL apagar a conferência anterior. Gravar, ler e apagar uma tese SHALL NOT chamar o modelo.

#### Scenario: Edição concorrente
- **GIVEN** uma tese na versão 3
- **WHEN** chega uma edição baseada na versão 2
- **THEN** a API responde `409`
- **AND** a tese guardada não muda

#### Scenario: Texto alterado
- **GIVEN** uma tese conferida como "de pé"
- **WHEN** o titular muda o texto
- **THEN** a tese guardada fica sem situação, motivo e referência

#### Scenario: Limite de teses
- **GIVEN** um titular com 60 teses
- **WHEN** ele grava a tese de mais um ativo
- **THEN** a API responde `422` com `reason` igual a `too_many`

#### Scenario: Outra conta
- **WHEN** uma conta lê as teses
- **THEN** a resposta traz só as teses dela

### Requirement: Conferência da tese contra dado público
A API SHALL conferir a tese de um ativo da carteira do titular contra os fundamentos públicos desse ativo, lidos no servidor, e SHALL guardar a situação, o motivo, o período de referência e a data. Com a referência igual à da última conferência, a API SHALL devolver a guardada, salvo pedido explícito. Para classe sem dado público, a API SHALL gravar `unknown` sem chamar o modelo. O pedido ao modelo SHALL NOT conter dado da carteira.

#### Scenario: Trimestre novo
- **GIVEN** uma tese conferida contra o terceiro trimestre e o quarto trimestre disponível
- **WHEN** a conferência é pedida
- **THEN** o modelo é chamado com os fundamentos até o quarto trimestre
- **AND** a tese guardada passa a referir o quarto trimestre

#### Scenario: Mesmo trimestre
- **GIVEN** uma tese já conferida contra o trimestre mais recente
- **WHEN** a conferência é pedida sem forçar
- **THEN** a situação guardada é devolvida, sem chamada ao modelo

#### Scenario: Classe sem dado
- **GIVEN** uma tese de um ativo de cripto
- **WHEN** a conferência é pedida
- **THEN** a situação gravada é `unknown`
- **AND** o teto do dia não é gasto

#### Scenario: Ativo fora da carteira
- **WHEN** a conferência é pedida para um ativo que o titular não tem
- **THEN** a API responde `404` com `reason` igual a `not_owned`

#### Scenario: Motivo reprovado
- **WHEN** o motivo devolvido pelo modelo é reprovado na conferência do texto
- **THEN** a API responde `502`
- **AND** a situação guardada antes continua

### Requirement: Balanço em linguagem simples compartilhado
A API SHALL gerar, para uma ação brasileira com demonstrativo trimestral, um resumo do último trimestre só com dado público do emissor, e SHALL guardá-lo por ativo e por período, compartilhado entre as contas. Enquanto o período for o mesmo, todo pedido SHALL receber o resumo guardado. O pedido ao modelo SHALL NOT conter nada do titular.

#### Scenario: Primeira conta
- **GIVEN** um ativo sem resumo guardado para o trimestre mais recente
- **WHEN** uma conta pede o resumo
- **THEN** a API gera, confere, guarda e devolve

#### Scenario: Segunda conta
- **GIVEN** o resumo do trimestre guardado
- **WHEN** outra conta pede o resumo do mesmo ativo
- **THEN** o resumo guardado é devolvido, sem chamada ao modelo

#### Scenario: Trimestre novo
- **GIVEN** um resumo guardado do terceiro trimestre e o quarto trimestre disponível
- **WHEN** o resumo é pedido
- **THEN** um resumo novo é gerado e substitui o anterior

#### Scenario: Ativo sem demonstrativo
- **WHEN** o resumo é pedido para um ativo sem demonstrativo trimestral
- **THEN** a API responde `404` com o motivo, sem chamar o modelo

### Requirement: Achados vistos por titular
A API SHALL guardar por titular os identificadores dos achados já vistos, até os 200 mais recentes, e SHALL devolvê-los só a esse titular. Marcar SHALL unir os identificadores enviados aos guardados, e SHALL descartar identificador fora do formato ou de tipo desconhecido. Ler e marcar SHALL NOT chamar o modelo nem gastar o teto do dia, e SHALL responder com a IA desligada.

#### Scenario: Dois aparelhos ao mesmo tempo
- **GIVEN** dois aparelhos da mesma conta marcando achados diferentes em paralelo
- **WHEN** as duas gravações terminam
- **THEN** a lista guardada contém os achados dos dois

#### Scenario: Identificador inválido
- **WHEN** um pedido traz um identificador de tipo desconhecido entre três válidos
- **THEN** os três válidos são guardados
- **AND** o inválido é descartado

#### Scenario: Limite
- **GIVEN** 200 identificadores guardados
- **WHEN** mais dez são marcados
- **THEN** ficam os 200 mais recentes

#### Scenario: Outra conta
- **WHEN** uma conta lê os achados vistos
- **THEN** a resposta traz só os dela

### Requirement: Guarda dos textos por titular
Os textos da IA por titular SHALL ficar no banco da API, fora do alcance de clientes, e SHALL ser lidos e gravados só com o titular do token. Nenhum documento guardado SHALL conter o pedido enviado ao modelo, valor em reais, saldo ou quantidade. Zerar a carteira SHALL apagar as cartas, as explicações e os achados vistos, e SHALL manter as teses. Nenhum registro SHALL conter texto, número ou identificador do titular.

#### Scenario: Duas contas com os mesmos achados
- **GIVEN** duas contas que enviam os mesmos achados na mesma semana
- **WHEN** cada uma pede a carta
- **THEN** cada uma recebe a própria carta
- **AND** a segunda não recebe o texto da primeira

#### Scenario: Reset
- **GIVEN** um titular com cartas, explicações e teses
- **WHEN** ele zera a carteira
- **THEN** as cartas, as explicações e os achados vistos deixam de existir
- **AND** as teses continuam

#### Scenario: Leitura com a IA desligada
- **GIVEN** a IA desligada pelo administrador
- **WHEN** o titular lê as cartas e as teses
- **THEN** a API as devolve
- **AND** um pedido de geração responde `503`
