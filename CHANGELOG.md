# Lista de atualizações — Hextech Manager (fork)

Resumo das melhorias adicionadas sobre o projeto original (`MarceloVarela/league-account-manager`).

## Idioma e interface
- **Inglês e Português em tempo real:** botão na barra superior e opção nas Configurações, cobrindo Contas, Visão Geral, Espólios, Configurações, Troca Rápida e menu da bandeja.
- **Aba Configurações unificada:** todas as opções que antes ficavam na janela separada "Avançado" passaram para dentro da aba Configurações (bloqueio por inatividade, Windows Hello, troca de senha mestra, vínculo ao perfil do Windows, método de entrada, tempo de espera, perfil de teclas do League, exportar/importar cofre, caminho do Riot Client, chave da Riot e painel de diagnóstico).
- **Ajustes visuais:** barras de derrota em vermelho pastel e janela da Troca Rápida posicionada corretamente acima da barra de tarefas.

## Login mais rápido
- **Encerramento imediato na troca por sessão salva:** corta a espera de 3 segundos ao fechar o cliente anterior.
- **Abertura direta do League sem travas:** usa o lançamento direto e acompanha o início do jogo rapidamente, sem perder tempo tentando apertar o botão Jogar quando o League já está abrindo.
- **Checagens mais curtas:** intervalos menores para detectar o login aceito e salvar a sessão.
- **Atualização em segundo plano:** leitura de elo, skins, espólios e partidas acontece depois que o jogo já está abrindo, sem segurar a tela de carregamento.

## Inicialização, bandeja e Troca Rápida
- **Abrir automaticamente com o Windows:** chave nas Configurações com escolha entre iniciar escondido na bandeja ou abrir a janela na tela.
- **Abrir sem pedir senha mestra:** desbloqueio automático vinculado ao usuário atual do Windows, mantendo o cofre protegido no disco.
- **Deixar aberto na bandeja ao fechar:** clicar no X esconde o aplicativo perto do relógio em vez de encerrar.
- **Troca Rápida em segundo plano:** opção para trocar de conta pelo acesso rápido sem abrir a janela na área de trabalho.
- **Fechar para a bandeja após entrar:** opção para mostrar o andamento do login e esconder o aplicativo de volta na bandeja assim que o League entrar.
- **Atalhos de teclado na Troca Rápida:** `Alt + \` seguido das teclas `1` a `9` para abrir direto as primeiras contas, ou digitar parte do nome e apertar `Enter`.

## Cliente da Riot e modo invisível
- **Vigia interno do Riot Client:** fecha apenas a janela do Riot Client depois que o League abre (opcional nas Configurações), sem mexer no jogo nem no Vanguard.
- **Chat do modo invisível corrigido:** saudação em português/inglês a cada abertura do League, correção em reconexões e sincronização do horário das respostas com a mensagem enviada para evitar mensagens fora de ordem.
