# BetterAnimations

Mod para **Proton Bus Simulator (PBSU)** via **MelonLoader** que adiciona física realista, transições suaves e desgaste mecânico às animações internas e estruturais dos ônibus — compatível com mods que seguem a nomenclatura padrão do jogo.

## Funcionalidades

### 1. Câmbio Manual e Alavanca (`SmoothGearLever`)
- Transição suave em **padrão H** entre as malhas reais de cada marcha do modelo 3D (1ª→2ª e 5ª→6ª diretas; demais passagens cruzando o neutro).
- Resistência mecânica configurável no engate (sincronizada com a troca real do simulador) e escolha de sensação **Suave** ou **Forte**.
- Folga no terminal/trambulador reagindo a buracos, ondulações e torque do motor conforme o estado de conservação.

### 2. Controles de Painel, Janelas e Carroceria (`SmoothPanelControls`)
- Interpolação suave entre estados `OFF`/`ON` e direcionais para:
  - Chave de seta (permanece acionada até ser desativada)
  - Chave de faróis, botões do painel, pinos das portas e bloqueio de diferencial
  - Maneco do freio de mão
  - Janelas, para-sol e tampões de teto

### 3. Portas Pneumáticas (`SmoothDoors`)
- Movimento não-linear com peso, inércia de partida e amortecimento no batente respeitando os parâmetros do script do mod.
- Dois estilos de fechamento/abertura: **Suave** ou **Forte (batida + quique no batente)**.
- Controle de velocidade independente para **Folha 1** e **Folha 2** (sem uma folha precisar esperar a outra).
- Folga vertical sutil no eixo em estados de conservação piores.

### 4. Limpadores com Física de Pêndulo (`SmoothWipers`)
- Movimento contínuo com inércia, desaceleração nos extremos e estacionamento suave (interruptível com desaceleração natural).
- Pausa proporcional ao modo normal/rápido e slider + campo numérico de velocidade.

### 5. Conservação, Vibração Mecânica e Folga de Direção (`ChassisVibration`)
- **5 estados de conservação**: `Novo`, `Seminovo`, `Usado`, `Desgastado` e `Sucata` (com controle contínuo de desgaste e intensidade), dirigidos pela telemetria real da suspensão de cada roda (`VPWheelCollider`) e RPM do motor.
- **Volante e coluna de direção**: balanço rígido ancorado na base da coluna, trancos de buraco no eixo real de giro e **folga mecânica na caixa de direção** (até ~90° em falso no modo Sucata, com auto-centralização por cáster em movimento e 100% do esterço preservado).
- **Interior e estrutura**:
  - Encostos dos bancos flexíveis ancorados na parede/pedestal (com giro de dobradiça na âncora da parede).
  - Catraca com balanço e **giro animado de 90°** ao registrar passagem.
  - Balaústres, abraçadeiras e botoeiras de parada sincronizados sem atravessamento.
  - Retrovisores externos (cabeça rígida na ponta do braço) e interno, para-sol, cofre do motor e parachoques/ponteiras frouxos no modo Sucata.
  - **Flambagem estrutural do assoalho** em arco para cima no corredor central em impactos verticais (com subdivisão automática da malha do piso para curvatura limpa).

## Requisitos

- **Proton Bus Simulator (PBSU)** com **MelonLoader** (`net6`)
- [`PBSLoaderCommonUtils`](https://github.com/Sebola3461/pbsu-loader) **v2.2+** (obrigatório)
- `PBSLoaderCommonInterface` (opcional, recomendado para o painel de configurações no menu lateral esquerdo via tecla `'`)

## Instalação

1. Baixe a versão mais recente de `BetterAnimations.dll` em [**Releases**](https://github.com/GuiFrr03/BetterAnimations/releases/latest).
2. Copie `BetterAnimations.dll` para a pasta `Mods/` do seu Proton Bus Simulator.
3. Abra o jogo e configure pelo menu lateral esquerdo (tecla `'`) em **Mods → BetterAnimations**.

## Compilação

Defina a variável de ambiente `PBS_DIR` ou passe `-p:GameDir` apontando para a pasta do jogo (com MelonLoader e `Il2CppAssemblies` gerados):

```powershell
dotnet build BetterAnimations.csproj -c Release -p:GameDir="C:\Caminho\Para\Proton Bus Simulator"
```

A DLL compilada será gerada em `bin/Release/net6.0/BetterAnimations.dll`.
