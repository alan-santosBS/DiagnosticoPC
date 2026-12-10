# Diagnóstico do PC

Programa para Windows que verifica a saúde do computador e mostra, de forma simples, o que está OK, o que precisa de atenção e **o que fazer** para resolver cada problema.

## Testes realizados

| Teste | O que verifica |
|---|---|
| **Sistema e estabilidade** | Versão do Windows, tempo ligado, uso de memória, espaço livre, reinício pendente, desligamentos inesperados, telas azuis e programas travando |
| **Segurança** | Antivírus, firewall, Windows Update, TPM, Secure Boot e UAC |
| **Drivers e dispositivos** | Dispositivos com erro ou sem driver |
| **Integridade do Windows** | Arquivos do sistema corrompidos (DISM), com opção de reparo automático |
| **Configuração da memória** | Pentes instalados, slots livres, dual channel e pentes diferentes |
| **Memória RAM** | Teste de gravação e leitura com vários padrões (rápido, normal ou intensivo) |
| **Discos** | Saúde do Windows, SMART detalhado (setores realocados, pendentes, erros de cabo), temperatura, espaço livre, erros no log e leitura da superfície (rápida, aprofundada ou completa). Dá para escolher quais discos testar |
| **Processador** | Teste de estresse com conferência dos cálculos e temperatura |
| **Placa de vídeo** | Driver, memória de vídeo e travamentos do driver |
| **Rede e internet** | Conexão, sinal do Wi-Fi, resposta do roteador e da internet, e DNS |
| **Erros de hardware** | Erros de CPU, memória e PCIe registrados pelo Windows (WHEA) |
| **Bateria** | Desgaste e ciclos de carga (notebooks) |

Ao final, o quadro **"O que fazer"** lista as ações em ordem de prioridade (urgente e recomendado), e é possível salvar um relatório em HTML.

> Nenhum teste grava dados nos discos: a leitura da superfície apenas lê.

## Requisitos

- Windows 10 ou 11 (64 bits)
- Permissão de administrador (o programa pede ao abrir). Sem ela, alguns testes ficam limitados, como a leitura da superfície, o SMART detalhado, o TPM e a integridade do Windows.

Para **usar** o exe não é preciso instalar nada: ele já inclui o .NET.

## Como compilar

É preciso ter o [.NET 10 SDK](https://dotnet.microsoft.com/download) instalado.

Dentro da pasta `DiagnosticoPC`, execute:

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o ..\publicar
```

O executável fica em `publicar\DiagnosticoPC.exe`.

Para testar durante o desenvolvimento (sem pedir administrador):

```powershell
dotnet build -c Debug
```

## Modo relatório (sem interface)

Executa os testes padrão e salva o resultado direto em um arquivo HTML:

```powershell
DiagnosticoPC.exe --relatorio "C:\caminho\relatorio.html"
```

Código de saída: `0` tudo certo · `1` pontos de atenção · `2` problemas encontrados · `3` falha ao executar.

## Estrutura do projeto

```
DiagnosticoPC/
├── Assets/          Ícone e logo
├── Core/            Resultados, execução dos testes, relatório HTML e funções auxiliares
├── Tests/           Cada teste (disco, memória, SMART, segurança, rede...)
├── App.xaml         Tema visual (cores e estilos)
├── MainWindow.xaml  Tela principal
└── app.manifest     Pede permissão de administrador
```

## Tecnologias

C# · .NET 10 · WPF · WMI (System.Management)