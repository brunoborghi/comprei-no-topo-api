# Plano de execução · API .NET 10

A [lista de origem](pendencias.md) fixa o escopo inicial. As tarefas funcionais continuam nos arquivos correspondentes. Este plano organiza sua resolução e as lacunas de engenharia encontradas na revisão. Não há autorização implícita para ativar integrações, migrar dados ou encerrar homologação.

## 1. Esteira e padrão comum

- [x] 1.1 Medir CI e CD, conferir checks obrigatórios e registrar como comparar, reverter e acompanhar consumo no [desenho](design.md).
- [x] 1.2 Incluir OpenSpec estrito, controle de arquivos sensíveis e [critérios comuns](../../../CONTRIBUTING.md) para pessoas e assistentes.
- [x] 1.3 Isolar cobertura, preservar testes do IL, manter os oito cenários em três grupos e reprovar agregação com relatório ausente.
- [ ] 1.4 Anexar o primeiro PR verde na nova matriz. Conferir relatórios, segredos ausentes e nenhum deploy em PR. Observar o primeiro CD autorizado e comprovar reaproveitamento ou contingência.
- [ ] 1.5 Comparar pelo menos 20 PRs aprovados e o consumo conforme design. Ajustar pesos ou paralelismo se a fila ou o custo aumentar. Não declarar ganho permanente com uma execução.

## 2. P0 · Integridade, segurança e contrato

- [ ] 2.1 Auditar todas as rotas e aliases de `Security/access.csv` contra captura e principal. Exercitar acesso alheio, expirado, revogado, escopo errado, indisponibilidade e identidade de tarefas. Comparar códigos e mensagens sem interpolar dados privados.
- [ ] 2.2 Publicar captura e amostras sintéticas para a tarefa 2.1 do app. Conferir os contratos ainda marcados como abertos de edição, widget, renda, evidência, mercado e configuração. Validar tipos livres, cabeçalhos, erros e unidades também por exemplos negativos. Registrar revisões compatíveis em ambos.
- [ ] 2.3 Resolver todas as linhas P0 do inventário. Validar revisão, escritor único, concorrência, idempotência, recuperação e custo por ação. Conferir cobertura e exceções financeiras com fonte independente, backup e duas contas. Submeter fiscal por exercício ao revisor. Não apagar, migrar ou reconciliar a conta para simular um aceite.
- [ ] 2.4 Rever modelo de ameaça de WIF, privilégios do executor, credenciais de tarefas, segredos e Logs. Provar recusa de origem e identidade inválidas e reversão de tráfego em ensaio isolado.

## 3. P1 · Arquitetura, design e legibilidade

- [ ] 3.1 Revisar os 15 arquivos acima de 500 linhas e registrar extração ou motivo para manter. Separar cálculo e montagem de `PortfolioConsolidationEngine`, leitura e persistência em `FirestoreSharedMarketRepository`, transporte, tradução e contingência nos serviços Gemini e Tesouro. Comparar resultados de domínio, custo e cancelamento a cada PR.
- [ ] 3.2 Reavaliar dependências de fornecedor, políticas de repetição, limite de cache e troca de fontes. Rastrear orçamento, validade, origem e número de chamadas por ação. Confrontar fontes com as janelas e condições originais das três mudanças BRAPI. Exigir operação oficial sem pendência antes de avançar a fase dependente.
- [ ] 3.3 Triar os pedidos de dados no registro de design do app, seções Backend e contrato e Telas que conversam. Conferir nulos, período, previsão, procedência, renda fixa, comparação, risco, extrato, preferências e máxima de 52 semanas. Registrar por campo disponibilidade atual, contrato proposto ou decisão de não oferecer. Sem inventar valores.
- [ ] 3.4 Resolver todas as linhas P1. Completar as ondas de configuração e recarga, compatibilidade com clientes antigos e reversão. Retirar o legado somente depois da tarefa 3.6 do app e da adoção observada. Validar histórico, widget e tarefa de alertas antes da ativação, com demonstração de idempotência e medição do atraso.

## 4. Fecho e manutenção

- [ ] 4.1 Revisar referências externas das actions por SHA, atualizações automatizadas, análise de dependências e detecção de segredos fora do código do PR. Definir política de exceção com motivo, responsável e vencimento. Testar um caso permitido e um bloqueado por controle antes de exigir no ruleset.
- [ ] 4.2 Reconciliar todas as marcações do [inventário](pendencias.md) e as origens arquivadas da própria área. Exigir evidência ou decisão explícita por ID, sem duplicar contagens. Atualizar especificações consolidadas, validar em modo estrito e arquivar somente com as pendências transferidas e rastreáveis.
