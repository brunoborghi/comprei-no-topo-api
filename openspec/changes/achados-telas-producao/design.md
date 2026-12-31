# Desenho

## Limite do risco

O relatório é calculado na leitura, a partir dos retornos já gravados. Não faz consulta nem cotação por ativo. O que cresce é a matriz: `n(n+1)/2` pares. Medido no teste `BoundedMatrix`, com 36 meses por ativo:

| Ativos na matriz | Linhas | Pares | JSON | Tempo |
|---|---|---|---|---|
| 20 | 25 | 210 | 31 kB | 1,0 ms |
| 25 | 45 | 325 | 49 kB | 1,5 ms |

O tempo não limita. O tamanho da resposta, sim: 40 ativos na matriz passariam do teto de 64 kB do teste. A linha custa cerca de 0,3 kB, por isso as posições abertas não têm limite de linhas e a matriz fica em 20, número que o app também escreve na tela.

O peso é o saldo do último mês. Sem saldo, vale o custo. Sem os dois, a posição tem linha e vai para o fim da fila da matriz. A saída continua em ordem alfabética.

## Vela do leilão

Juntar exige tudo isto: intervalo intradiário, última vela, volume zero, quatro preços iguais, mesmo dia da vela anterior e horário a partir do fim do pregão informado pela fonte. O horário é comparado no fuso da bolsa, porque a fonte pode já informar o pregão seguinte.

- **Fechamento, máxima e mínima** passam a incluir o preço do leilão. Abertura, hora e volume são os da vela anterior.
- **Estados Unidos:** com o pregão aberto, o ponto é o preço atual e continua como está. Depois do fechamento, vale a mesma regra da B3.
- **Cripto:** a fonte informa um pregão de quase 24 horas. Sessão acima de 23 horas não tem leilão, e nada muda.
- **Diário, semanal e mensal:** a fonte já inclui o leilão na vela.

A leitura da BRAPI (1 e 5 dias) não muda: não há registro de que ela acrescente esse ponto.
