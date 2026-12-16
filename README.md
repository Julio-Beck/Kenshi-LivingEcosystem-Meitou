# LivingEcosystem — Ecossistema Vivo, Geopolítica e Simulação Dinâmica para Kenshi (MeitouClient)

Code Mod em C# / **.NET 11** construído sobre a API oficial do **MeitouClient (`v0.33.0`, API v9+)** implementando a arquitetura em 3 camadas da especificação SDD:

- **Camada 1 (`LivingEcosystem.Core`)** — Motor Estratégico determinístico off-screen:
  - Economia dinâmica com oferta/demanda por cidade, consumo contínuo, precificação flutuante (`0.55x` a `3.0x`), caravanas orientadas por lucro e impacto de interceptação.
  - Simulação de guerra off-screen com consumo real de pools (`Cats`, `Supplies`, `Manpower`), atrito logístico por distância, conquista/arraso dinâmico, erradicação total de facções, diáspora, Governance Cap e coalizões de contenção.
  - IA Estratégica com Índice de Desespero, protocolos anti-snowball (racionamento Rusted/Shoddy, sabotagem assimétrica de caravanas de comida, mobilização forçada) e facções *Playing Tall* (upgrade de infraestrutura, expedições punitivas cirúrgicas e sanções comerciais).
  - Diplomacia avançada: vassalagem bilateral (jogador e IA), overextension, matriz cultural/tabus, **Falsa Submissão em 3 fases** (fachada pública → estoque clandestino → golpe coordenado), contraespionagem e unificação de facções.
  - Serialização binária isolada (`StrategicSaveSerializer`) para `meitou-mods/living_ecosystem.dat` e hash determinístico (`FnvStateHasher` → `IStateHashed`).
- **Camada 2 (`LivingEcosystem/Bridge`)** — World Bridge integrada ao MeitouClient:
  - `ITickSystem` (`Inputs` + `SlowWorld`), `IStateHashed`, `IModSaveData`, `IWorldReady`, `ISnapshotSource`, `IPausedCommandHandler`, `ITradePriceFilter`, `IOffscreenFightRule`, `IPlatoonObserver` e `IRelationChangeObserver`.
  - Condições e efeitos de diálogo customizados (`1100+`, acima da faixa reservada `1000–1006`).
- **Camada 3 (`LivingEcosystem/Ui` & `LivingEcosystemMod.cs`)** — Interface e Ferramentas de Teste:
  - Marcadores geopolíticos dinâmicos no mapa-múndi (`AddMapMarkers`) com cores por estado (estável, escassez, cerco, ruína) e tooltips completos.
  - Configurações nativas na aba **Settings → Mods** (`AddSettings`).
  - Comandos no menu **F10 Debug** e no **Console de Desenvolvedor**.

---

## Como Testar

### 1. Testes Automatizados (sem precisar abrir o jogo)
Requer **.NET 11 SDK**:
```bash
dotnet test -c Release
```

### 2. Instalar e Testar no MeitouClient (v0.33.0+)
Copie a pasta `mod/LivingEcosystem/` inteira para a pasta `mods` do seu Kenshi:
```
Kenshi/mods/LivingEcosystem/
  LivingEcosystem.mod
  meitou.json
  LivingEcosystem.Core.dll
  LivingEcosystem.dll
```
1. Abra o **Meitou Launcher**, ative `LivingEcosystem` e clique em **Play**.
2. Abra o **Mapa-Múndi (M)** para ver os marcadores geopolíticos e tooltips de cada cidade.
3. Abra o menu **F10 (Debug)** para testar diretamente:
   - `LE: Step 1 Strategic Tick` / `LE: Step 10 Strategic Ticks`
   - `LE: Trigger Food Shortage (townId)` (ex: `heft`)
   - `LE: Declare War (facA facB)` (ex: `holy_nation united_cities`)
4. Abra o **Console de Desenvolvedor** e use os comandos:
   - `le-status` — resumo global e eventos recentes
   - `le-towns` — estoque, guarnição, tier de equipamento, multiplicadores de preço e agitação
   - `le-factions` — Cats, Suprimentos, Manpower, Desespero %, protocolos de crise e vassalos
   - `le-tick 5` — avança 5 ticks estratégicos (funciona até com o jogo pausado!)
   - `le-war holy_nation united_cities` — declara guerra
   - `le-vassal player tech_hunters pragmatic` — vassalagem pragmática
   - `le-vassal united_cities flotsam_ninjas` — força submissão (ativa Falsa Submissão!)
   - `le-inspect united_cities flotsam_ninjas` — contraespionagem contra complô clandestino
   - `le-intercept 1` — simula interceptação de caravana ativa

### 3. Validar Determinismo com `meitou-tools`
Na pasta do MeitouClient:
```bash
./meitou-tools mod-check "<pasta-do-save>" --mod "<caminho>/Kenshi/mods/LivingEcosystem"
```

## Recompilar e Empacotar o Mod
```bash
dotnet build src/LivingEcosystem/LivingEcosystem.csproj -c Release
cp src/LivingEcosystem/bin/Release/net11.0/LivingEcosystem.Core.dll mod/LivingEcosystem/
cp src/LivingEcosystem/bin/Release/net11.0/LivingEcosystem.dll mod/LivingEcosystem/
```
