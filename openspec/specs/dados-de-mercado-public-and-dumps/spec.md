# dados-de-mercado-public-and-dumps Specification

## Purpose
Define as leituras de mercado servidas pela API: séries oficiais, identidade dos instrumentos, notícias, calendário e históricos já materializados.

## Requirements

### Requirement: Identidade dos instrumentos, origem e unidades
Todo valor consumido pelos novos contratos SHALL manter identidade, unidade, origem, natureza e referência temporal rastreáveis sem confundir ausência com zero.

#### Scenario: O mesmo emissor possui duas classes de ação e uma delas muda de ticker
- **WHEN** o mesmo emissor possui duas classes de ação e uma delas muda de ticker
- **THEN** os históricos seguem o instrumento correto e dados comuns do emissor podem ser compartilhados sem fundir posições

#### Scenario: Uma resposta contém zero observado, ausência, preço vencido e valor ilustrativo
- **WHEN** uma resposta contém zero observado, ausência, preço vencido e valor ilustrativo
- **THEN** as quatro situações continuam distinguíveis no JSON, no modelo Dart e nos consumidores

#### Scenario: Ambiguidade de identidade
- **WHEN** o mesmo símbolo está ativo em duas praças e a consulta omite a praça
- **THEN** o serviço pede desambiguação ou devolve candidatos sem juntar as séries das duas listagens

### Requirement: Séries oficiais, calendários e sincronização incremental
Cada execução da coleta SHALL publicar apenas partições verificadas e informar cobertura, revisão e lacunas por fonte sem depender de amostra silenciosa de usuários.

#### Scenario: O mesmo período é carregado duas vezes e uma observação foi retificada
- **WHEN** o mesmo período é carregado duas vezes e uma observação foi retificada
- **THEN** uma nova revisão substitui somente os pontos alterados, preserva histórico da origem e não duplica eventos

#### Scenario: O arquivo está incompleto ou o provedor indisponível
- **WHEN** o arquivo está incompleto ou o provedor indisponível
- **THEN** a última versão íntegra permanece datada e a sincronização informa intervalos pendentes sem publicar sucesso integral

#### Scenario: Comparação pública reproduzível
- **WHEN** uma série SGS aparece em unidade diária em uma consulta e anual em outra
- **THEN** a comparação registra as bases, aplica apenas transformação documentada e guarda divergências sem alterar a fonte para forçar igualdade

### Requirement: Cotações, macroeconomia, Focus, Tesouro e fluxo
Cada série SHALL informar sua própria origem e referência temporal e distinguir estimativa, negociação, observação e coleta.

#### Scenario: Uma única série foi atualizada e as outras usam referência ou estão vencidas
- **WHEN** uma única série foi atualizada e as outras usam referência ou estão vencidas
- **THEN** o carimbo recente só vale para a série correspondente e nenhuma referência vira cotação operacional

#### Scenario: Faltam preços de comparação ou dois intervalos têm frequências incompatíveis
- **WHEN** faltam preços de comparação ou dois intervalos têm frequências incompatíveis
- **THEN** a variação fica indisponível sem inventar zero, enquanto uma variação medida de zero é mantida

#### Scenario: Mudança de ano no Focus
- **WHEN** a fonte publica um horizonte posterior a 2029 com apenas três observações semanais
- **THEN** o novo ano é consultável e o histórico mostra somente as semanas realmente disponíveis

### Requirement: Contrato das leituras de mercado
A API MUST preservar a origem, datas, cobertura e lacunas dos dados. O prefixo legado `/api/market` continua compatível com as rotas correspondentes de `/api/v1/intelligence`.

#### Scenario: Cliente no prefixo legado
- **WHEN** um investidor autorizado consulta macro, Tesouro, fluxo ou demonstrativos por `/api/market` ou pela rota correspondente de `/api/v1/intelligence`
- **THEN** as duas rotas devolvem o mesmo contrato, com origem, datas e lacunas

#### Scenario: Demonstrativo inexistente
- **WHEN** não há demonstrativo para o ticker consultado
- **THEN** a API responde `404`, sem dado ilustrativo

### Requirement: Preservação de históricos na E03
A API MUST preservar demonstrativos, dividendos, eventos corporativos, taxas, curvas e fluxo disponíveis na instância. Cotações e composição do Ibovespa preservam a contagem do manifesto. As oito famílias permanecem acessíveis para diagnóstico.

#### Scenario: Consulta de status de arquivo por versão anterior
- **GIVEN** um investidor autorizado
- **WHEN** ele consulta `GET /api/market/dumps/status` ou `GET /api/v1/intelligence/dumps/status`
- **THEN** recebe o estado local das oito famílias sem acionar ingestão ou publicação

#### Scenario: Nova instância sem séries locais
- **GIVEN** apenas um manifesto e nenhuma série disponível
- **WHEN** o serviço reinicia
- **THEN** mantém as fontes automáticas e o histórico durável, sem criar observações a partir da contagem do manifesto

### Requirement: Cobertura das notícias e agenda de eventos
O feed e o calendário SHALL identificar cobertura por fonte e manter publicação, data do evento e coleta independentes.

#### Scenario: Uma notícia se repete em dois lotes ou um evento aparece sem data
- **WHEN** uma notícia se repete em dois lotes ou um evento aparece sem data
- **THEN** há um item por identidade e a ausência da data é explícita

#### Scenario: Todas as fontes de uma janela falham
- **WHEN** todas as fontes de uma janela falham
- **THEN** a API informa indisponibilidade em vez de uma lista vazia
