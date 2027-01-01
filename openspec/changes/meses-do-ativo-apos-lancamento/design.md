# Decisões

- **Só o que já foi coletado.** A escrita não espera fonte externa. O fechamento guardado vale por até sete dias, o prazo da reconciliação. Ativo sem fechamento guardado continua sem os meses até ela.
- **Base dos fechamentos.** Os desdobramentos vêm do mesmo documento dos proventos. Ativo sobre o qual o Yahoo nunca respondeu segue a regra antiga, como na reconciliação.
- **Consultas do extrato.** Não leem fechamentos. A leitura extra é só das escritas.
- **Custo.** Um documento a mais do Firestore por ativo listado a cada escrita. Nenhum pedido a BRAPI, B3 ou Yahoo.
- **Atualização sem ação do titular.** O app já pede a reconciliação na primeira abertura de cada dia quando o relatório é de um dia anterior. Recalcular na leitura ou numa rotina gravaria a carteira sem pedido, com risco de conflito com uma escrita, para ganhar no máximo um dia. Não foi feito.
- **Limite conhecido.** Se o Yahoo falha para um ativo com fechamento guardado há mais de sete dias, a reconciliação o publica sem os meses.
