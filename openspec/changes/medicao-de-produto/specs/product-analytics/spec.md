# Delta: product-analytics

## ADDED Requirements

### Requirement: Eventos do servidor pelo catálogo
A API SHALL enviar ao Google Analytics somente os eventos de origem servidor definidos no catálogo do app, com os nomes, os parâmetros e os valores de lista fechada que ele define. A API MUST NOT enviar evento de nome ou parâmetro livre.

#### Scenario: Evento fora do catálogo
- **GIVEN** uma fábrica de evento cujo nome não consta da cópia do catálogo
- **WHEN** os testes rodam
- **THEN** o teste de catálogo falha e cita o evento

#### Scenario: Parâmetro a mais
- **GIVEN** `notice_sent` montado com um parâmetro que o catálogo não lista
- **WHEN** os testes rodam
- **THEN** o teste de catálogo falha

### Requirement: Aviso enviado medido
A API SHALL enviar `notice_sent` uma vez para cada aviso gravado para uma conta, com o tipo do aviso, o código do ativo e o resultado do envio ao aparelho. Execução de ensaio MUST NOT enviar.

#### Scenario: Aparelho recebeu
- **GIVEN** um alerta de preço atingido e a conta com um aparelho registrado
- **WHEN** o aviso é gravado e o envio ao aparelho é aceito
- **THEN** `notice_sent` sai com o tipo `price` e o resultado `sent`

#### Scenario: Conta sem aparelho
- **GIVEN** um aviso gravado para uma conta sem aparelho registrado
- **WHEN** a avaliação termina
- **THEN** `notice_sent` sai com o resultado `no_device`

#### Scenario: Ensaio
- **GIVEN** a avaliação de alertas em modo de ensaio
- **WHEN** um alerta seria disparado
- **THEN** nenhum evento é enviado

### Requirement: Rotina medida
A API SHALL enviar `server_job_completed` uma vez ao fim de cada execução de rotina que de fato rodou, qualquer que seja o número de partes reservadas, com a rotina, a duração e se o resultado foi completo ou parcial, e `server_job_failed` quando a rotina falha, com o tipo da falha. Reserva perdida para outra instância MUST NOT gerar evento. Evento de rotina MUST NOT carregar identificador de conta.

#### Scenario: Rotina concluída
- **WHEN** a coleta oficial termina com todas as fontes lidas
- **THEN** `server_job_completed` sai com o resultado `ok` e a duração

#### Scenario: Leitura incompleta
- **WHEN** uma rotina termina com parte das fontes sem resposta
- **THEN** `server_job_completed` sai com o resultado `partial`

#### Scenario: Reserva perdida
- **GIVEN** duas instâncias disputando a mesma janela de uma rotina
- **WHEN** uma delas perde a reserva de todas as partes
- **THEN** ela não envia evento

#### Scenario: Rotina por carteira
- **WHEN** o preenchimento do histórico roda para várias carteiras
- **THEN** um evento é enviado para a rodada
- **AND** ele não traz identificador de conta

### Requirement: Preferência da conta respeitada
A API MUST NOT enviar evento ligado a uma conta quando a medição está desligada no perfil dela, nem quando a leitura do perfil falha. Perfil sem a preferência SHALL valer como ligada.

#### Scenario: Medição desligada
- **GIVEN** uma conta com a medição desligada no perfil
- **WHEN** um aviso é gravado para ela
- **THEN** o aviso é gravado e enviado ao aparelho
- **AND** `notice_sent` não é enviado

#### Scenario: Perfil ilegível
- **GIVEN** a leitura do perfil falhando
- **WHEN** um aviso é gravado
- **THEN** `notice_sent` não é enviado

### Requirement: Envio sem efeito sobre a rotina
O envio de um evento MUST NOT alterar o resultado da rotina ou do aviso, MUST NOT lançar exceção e MUST terminar em até 2 segundos. O evento MUST NOT carregar tempo de engajamento nem sessão.

#### Scenario: Google Analytics fora do ar
- **GIVEN** o endpoint de medição sem resposta
- **WHEN** a avaliação de alertas roda
- **THEN** os avisos são gravados e enviados como antes
- **AND** a avaliação devolve o mesmo resultado

### Requirement: Sem dado sensível e sem segredo em registro
Nenhum evento MUST carregar título ou corpo de aviso, valor, quantidade, preço, e-mail, nome, mensagem de exceção ou URL. A falha SHALL ser enviada pelo tipo. O segredo do envio MUST NOT aparecer em registro, em arquivo versionado nem em resposta da API.

#### Scenario: Aviso de provento
- **GIVEN** um aviso cujo corpo traz o valor por cota
- **WHEN** `notice_sent` é montado
- **THEN** o evento traz o tipo, o código do ativo e o resultado
- **AND** não traz o valor nem o texto do aviso

#### Scenario: Falha no envio
- **WHEN** o envio de um evento falha
- **THEN** o registro traz o nome do evento e o tipo da exceção
- **AND** não traz a URL nem o segredo

### Requirement: Desligado sem configuração
Sem o identificador do fluxo e o segredo no ambiente, a API MUST NOT fazer nenhuma chamada de medição. Testes e CI MUST NOT enviar eventos.

#### Scenario: Ambiente de desenvolvimento
- **GIVEN** a API sem as duas variáveis de medição
- **WHEN** uma rotina roda
- **THEN** nenhuma chamada ao Google Analytics é feita
