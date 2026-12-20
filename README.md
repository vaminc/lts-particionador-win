# Lts Particionador win

[![Licença: MIT](https://img.shields.io/badge/licen%C3%A7a-MIT-green.svg)](LICENSE)

Particionador para Windows 10/11 (x64) com interface gráfica (WPF) e linha de comando (`mp`),
construído diretamente sobre as APIs nativas do Windows — **sem WMI Storage, sem VDS e sem
System.Management**.

- `portable\LtsParticionadorWin.exe` — aplicativo gráfico (solicita UAC / administrador).
- `portable\mp.exe` — utilitário de linha de comando para scripts e automação.

Os dois executáveis são **self-contained, single-file (win-x64)**: não precisam do .NET
instalado nem de arquivos auxiliares.

## Capturas de tela

| Tema escuro | Tema claro |
| :---: | :---: |
| ![Interface — tema escuro](screenshots/app-dark.png) | ![Interface — tema claro](screenshots/app-light.png) |

> As imagens acima são ilustrativas e foram geradas com dados de demonstração (discos e partições
> fictícios); nenhum dado real do computador é exibido.

## Requisitos

- Windows 10 (build 19041 ou mais recente) ou Windows 11, x64.
- Privilégios de administrador (o app gráfico já pede elevação pelo manifesto; o `mp` deve ser
  executado em um prompt elevado).
- Para operações em disco: disco físico, VHD/VHDX anexado ou unidade removível.

## Segurança

- **Backup automático da tabela de partições** antes de qualquer escrita destrutiva (criar,
  excluir, encolher, estender, formatar, inicializar disco ou restaurar backup). Os arquivos
  `.bkp` ficam em `%ProgramData%\LtsParticionadorWin\Backups` (ou na pasta indicada por
  `--backup-dir` no CLI) e podem ser restaurados com o botão **Restaurar backup** ou com
  `mp restore <arquivo.bkp> -y`.
- Toda gravação de setores (MBR/GPT) é **validada por releitura** e seguida de flush e de
  `IOCTL_DISK_UPDATE_PROPERTIES`, para que o Windows reconheça a nova tabela imediatamente.
- Partições protegidas (partição do sistema/Windows, partição ativa de inicialização MBR,
  partição reservada do sistema) são bloqueadas para exclusão, formatação, encolhimento,
  extensão e alteração de rótulo/letra.
- A restauração de backup é recusada se o número total de setores do disco for diferente do
  registrado no arquivo.
- Antes de escrever, o programa confere limites, sobreposições, alinhamento e tamanho mínimo.

> **Aviso:** alterar partições envolve risco de perda de dados. Faça backup dos seus arquivos
> importantes antes de qualquer operação. Leia `DISCLAIMER.txt`.

## Funcionalidades

### Interface gráfica (`LtsParticionadorWin.exe`)

- Janela compacta por padrão (**820×520**), com cantos e bordas redimensionáveis pelo mouse
  (alça no canto inferior direito; mínimo **680×450**) e layout que se adapta ao tamanho.
- Lista os discos físicos detectados com estilo (MBR/GPT/Raw), modelo, tamanho e número de
  partições; discos do sistema são marcados com o selo **Sistema**.
- Mapa visual proporcional do disco com segmentos coloridos por tipo (básico, não alocado,
  EFI/sistema, reservado, recuperação, outro) e legenda; clique em um segmento para selecioná-lo.
- Tabela de partições e espaços não alocados com tipo, tamanho, início, letra, sistema de
  arquivos, rótulo e situação (espaço livre em % ou motivo de proteção).
- Barra de ações: **Novo volume**, **Estender**, **Encolher**, **Formatar**, **Rótulo**,
  **Letra**, **Inicializar disco** e **Excluir partição**, habilitados conforme a seleção.
- Títulos: **Tema claro/Tema escuro** (alterna o tema), **Backup da tabela**, **Restaurar backup** e **Atualizar**.
- Tema escuro por padrão, com contraste ajustado para janela, diálogos, tabela, mapa do disco e
  registro; a escolha é salva em `%LOCALAPPDATA%\LtsParticionadorWin\theme.txt`. A opção
  `--theme dark|light|system` (também `--theme escuro|claro|sistema`) define o tema ao abrir.
- Painel **Registro** com o log detalhado da operação, atualizado em tempo real.

Operações disponíveis:

| Operação | Observações |
| --- | --- |
| Novo volume | MBR ou GPT; tamanho livre/total, sistema de arquivos NTFS/exFAT/FAT32/Raw, rótulo, letra automática/nenhuma/específica; formatação rápida ou completa. |
| Estender | Usa o espaço não alocado imediatamente após a partição; NTFS (crescimento online via `IOCTL_DISK_GROW_PARTITION` + `FSCTL_EXTEND_VOLUME`). |
| Encolher | NTFS não-sistema via `FSCTL_SHRINK_VOLUME` (prepare/commit/abort) + redução da partição; exige que o NTFS consiga realocar todos os dados para o novo tamanho. |
| Formatar | NTFS, exFAT ou FAT32 (rápida ou completa) via `format.com`, com rótulo aplicado por `SetVolumeLabelW`. |
| Rótulo / Letra | Alteração de rótulo e atribuição/remoção de letra de unidade (`SetVolumeLabelW`, `SetVolumeMountPointW`, `DeleteVolumeMountPointW`). |
| Inicializar disco | Cria MBR ou GPT em disco Raw, com alinhamento em 1 MiB. |
| Excluir partição | Bloqueia e desmonta o volume, remove a letra e apaga a entrada da tabela. |

### Linha de comando (`mp.exe`)

```
mp <comando> [argumentos] [opções globais]
```

| Comando | Descrição |
| --- | --- |
| `list` / `ls` `[--json]` | Lista os discos físicos. |
| `info <disco> [--json]` | Mostra partições, volumes e espaços livres do disco. |
| `create <disco> [opções] -y` | Cria uma partição (`--size`, `--region <lba>`, `--fs ntfs\|exfat\|fat32\|raw`, `--label`, `--letter auto\|none\|D..Z`, `--full`). |
| `delete <disco> <partição> -y` | Exclui a partição. |
| `format <disco> <partição> [opções] -y` | Formata o volume (`--fs`, `--label`, `--full`). |
| `shrink <disco> <partição> (--by <tam> \| --to <tam>) -y` | Encolhe volume NTFS e partição. |
| `extend <disco> <partição> [--by <tam>] -y` | Estende a partição no espaço livre adjacente (sem `--by`: máximo). |
| `letter <disco> <partição> <letra\|none>` | Atribui (D..Z) ou remove a letra de unidade. |
| `label <disco> <partição> <texto>` | Define/limpa (`""`) o rótulo do volume. |
| `init <disco> <mbr\|gpt> -y` | Inicializa um disco sem tabela. |
| `backup <disco>` | Salva um backup da tabela de partições. |
| `restore <arquivo.bkp> -y` | Restaura uma tabela a partir de um backup. |
| `help` | Mostra a ajuda. |

Opções globais:

- `--backup-dir <pasta>` — pasta de backup (padrão: `%ProgramData%\LtsParticionadorWin\Backups`).
- `-v`, `--verbose` — mostra o registro detalhado em tempo real.
- `-y`, `--yes` — confirma operações destrutivas (obrigatório para `create`, `delete`, `format`,
  `shrink`, `extend`, `init`, `restore`).

Tamanhos usam unidades binárias (`1KB = 1024 B`, `1MB = 1024 KB`, `1GB = 1024 MB`).

Exemplos:

```
mp list
mp info 3
mp create 4 --size 2GB --fs ntfs --label Testes --letter auto -y -v
mp extend 4 2 -y
mp shrink 4 2 --to 1GB -y
mp delete 4 2 -y
mp backup 4
mp restore "C:\ProgramData\LtsParticionadorWin\Backups\disco4-mbr-AAAAMMDD-HHMMSS-mmm.bkp" -y
```

## Limitações conhecidas

- **Encolher:** somente NTFS não-sistema, e apenas até onde o próprio NTFS conseguir realocar
  seus dados/metadados (limite informado pelo Windows). Se o NTFS recusar (erro 5), o comando
  cancela a redução e informa o motivo; não há movimentação de arquivos fora do NTFS.
- **Estender:** somente NTFS/ReFS com espaço livre imediatamente após a partição; partições
  estendidas/lógicas MBR não são suportadas.
- **Tabela MBR:** limite de 2 TiB e 4 partições primárias (sem partições lógicas/estendidas).
- **GPT:** suporta discos grandes; a tabela protetora e a tabela de backup são gravadas e
  verificadas.
- **Sistemas de arquivos:** NTFS, exFAT, FAT32 e Raw (sem formatação). Rótulos FAT32/exFAT são
  limitados a 11 caracteres (FAT32 pode ser convertido em maiúsculas pelo Windows).
- **Discos dinâmicos, Storage Spaces, BitLocker e volumes ReFS** não foram testados e podem não
  ser reconhecidos plenamente.
- **`mp list`/`mp info`:** abrem os discos físicos com `CreateFileW` (`\\.\PhysicalDriveN`), o
  que no Windows exige privilégios de administrador na maioria das instalações.
- **Testes:** toda a validação de escrita foi feita em discos virtuais VHDX (MBR e GPT); não
  execute operações destrutivas em discos reais sem ter certeza absoluta e backup dos dados.

## Compilação a partir do código-fonte

Requer .NET 10 SDK (win-x64) e Windows.

```
dotnet build LtsParticionadorWin.slnx -c Release
dotnet test tests\LtsParticionadorWin.Tests\LtsParticionadorWin.Tests.csproj -c Release
```

Para gerar novamente a pasta `portable\` (self-contained, single-file):

```
powershell -ExecutionPolicy Bypass -File build\publicar.ps1
```

### Estrutura

- `src\LtsParticionadorWin.Core` — modelos, leitura/escrita de MBR e GPT, CRC32, planejamento de
  layout, formatação de tamanhos e backup/restauração da tabela de partições.
- `src\LtsParticionadorWin.Native` — P/Invoke e `DiskService`: enumeração de discos e volumes,
  `DeviceIoControl`, `FSCTL_SHRINK_VOLUME`, `IOCTL_DISK_GROW_PARTITION`, `FSCTL_EXTEND_VOLUME`,
  `IOCTL_DISK_UPDATE_PROPERTIES`, montagem de volumes, `format.com`, `SetVolumeLabelW`.
- `src\LtsParticionadorWin.Cli` — executável `mp`.
- `src\LtsParticionadorWin.App` — interface WPF (`LtsParticionadorWin.exe`), com manifesto
  `requireAdministrator`.
- `tests\LtsParticionadorWin.Tests` — testes unitários xUnit do núcleo (33 testes).

## Licença

MIT — veja `LICENSE`. Aviso de responsabilidade em `DISCLAIMER.txt`.
