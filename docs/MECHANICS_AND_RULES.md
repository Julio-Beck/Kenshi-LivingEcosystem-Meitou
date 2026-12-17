# LivingEcosystem — Documento Vivo de Regras e Mecânicas

> **Propósito:** Base canônica de conhecimento, regras de negócio, fórmulas de balanceamento e restrições técnicas implementadas no mod **LivingEcosystem** para **Kenshi / MeitouClient (.NET 11, API v7+)**.  
> Toda nova mecânica, ajuste de balanceamento ou regra validada em gameplay deve ser mantida atualizada neste documento.

---

## 1. Arquitetura em 3 Camadas

1. **Camada 1 — Motor Estratégico (`LivingEcosystem.Core`):**
   - Simulação determinística *off-screen* executada em `SlowWorld` (padrão: a cada `600` ticks de `SlowWorld`, configurável em `Settings → Mods → LivingEcosystem` entre `60` e `3600`).
   - Implementa `IStateHashed` (determinismo estrito, sem `System.Random` ou relógio de parede) e `IModSaveData` (serialização binária isolada em `meitou-mods/living_ecosystem.dat`, preservando intactos os saves originais do Kenshi).
2. **Camada 2 — Ponte Física de Mundo (`LivingEcosystem/Bridge`):**
   - Converte decisões estratégicas em entidades e efeitos reais no mundo 3D: preços dinâmicos nas lojas (`ITradePriceFilter`), pelotões físicos marchando pelas estradas (`PhysicalCampaignBridge`), combate real nos portões, troca física de cidade (`ApplyTownVersion`) e destruição física de prédios (`Fixtures.SetRuined`).
3. **Camada 3 — Interface e Feedback (`LivingEcosystem/Ui`, `LivingEcosystemMod.cs`):**
   - Mapa-Múndi interativo com áreas territoriais coloridas por facção (`icons/territory_disc.png`) e botão liga/desliga (`Territories`), painel nativo arrastável (`WORLD` / `World Status`), pílula automática de cidade atual, banners filtrados apenas para grandes eventos geopolíticos (máx. 1 por tick), menu `F10 Debug`, comandos de console e logs segmentados exportáveis (`le-log-bundle`).

---

## 2. Guerra, Mobilização Finita e Conquista Real

### 2.1. Regra de Ouro — Zero Conquista Mágica à Distância
- Em mundo vivo (`WarEngine.RequirePhysicalArrivalForConquest = true`), **nenhuma cidade perde guarnição ou muda de dono magicamente à distância**.
- Para atacar uma cidade inimiga, a facção atacante precisa **mobilizar e despachar um exército físico real** que marche pelas estradas até a cidade alvo.
- Se o exército for destruído/interceptado no caminho, o ataque **fracassa** e a cidade alvo não sofre dano.

### 2.2. Cálculo Inteligente de Força Necessária
Antes de atacar, a facção avalia a defesa estimada da cidade alvo contra a qualidade média de seus próprios guerreiros:
- **Defesa alvo:** `GarrisonStrength × (0.60 + GarrisonQuality / 100) × (1.20 se GarrisonStrength > 20)`.
- **Qualidade por guerreiro do atacante:**
  - `Honorable` (Shek Kingdom): `1.45` (guerreiros de elite — precisam de menos números por guarda inimigo).
  - `Scientific` (Tech Hunters): `1.30`.
  - `Fanatic` (Holy Nation): `1.15`.
  - `Slaver` / `Mercantile` (United Cities): `1.10`.
  - `MinorBandit` / `Criminal`: `0.90`.
  - Bônus de tecnologia: `+0.05 × TechLevel`.
- **Tamanho necessário:** `Clamp(ceil(targetDefense / unitQuality × 1.15), 15, 80)` soldados (exércitos reais sem teto artificial de FPS, capazes de vencer guarnições pesadas de capitais como Squin, Stack e Blister Hill).

### 2.3. Tropas 100% Finitas, Reservas Obrigatórias e Reforço do Interior
- **Sem spawn infinito:** cada soldado enviado é **debitado fisicamente** de `Faction.Manpower` e do excedente de `Town.GarrisonStrength` das cidades doadoras, além de `Supplies` (`1.2` por soldado) e `Cats` (`25` por soldado).
- **Reserva mínima obrigatória por cidade (nenhuma cidade se esvazia):**
  - Cidade na **fronteira / sob cerco / `Unrest >= 40`**: mantém no mínimo **50% de `GarrisonMax`** em casa.
  - Cidade no **interior seguro**: mantém no mínimo **30% de `GarrisonMax`** em casa.
- **Sem ataques suicidas:** se a facção não conseguir reunir pelo menos **70%** da força necessária sem violar as reservas (ou sem `Supplies`/`Cats`), **ela não ataca**. Em vez disso, cidades do interior transferem reforços (até `+10` por tick) para fortalecer a cidade de fronteira.

### 2.4. Critério de Vitória e Conquista na Cidade
- **Quando a cidade está carregada em 3D (jogador presente):**
  - Guardas conscientes de pé dentro do raio da cidade (`280` unidades) seguram a cidade.
  - **Guardas desmaiados / em coma / fingindo de morto (`Unconscious || Coma || PlayingDead`):** continuam contando como defensores por até **100 segundos de jogo** (`UnconsciousDisregardSeconds = 100.0`). Passando de 100s, passam a ser **desconsiderados** (se acordarem antes, voltam a contar).
  - **Guardas fugindo (`Fleeing`):** deixam de contar imediatamente como defensores da cidade.
  - A cidade **só cai** se houver atacantes vivos (`aliveAttackers > 0`) e **0 defensores ativos** (`activeDefenders == 0`) por 3 checagens consecutivas nos portões.
- **Quando o exército chega *off-screen* (jogador longe):**
  - Apenas **após** o pelotão marchar todo o trajeto e chegar fisicamente nos portões da cidade alvo, é resolvido 1 assalto de cerco (com bônus de fortificação `+35%` para muralhas) e aquela onda é consumida, exigindo múltiplas expedições que sobrevivam à estrada para derrubar grandes cidades.

---

## 3. Comportamento 3D dos Exércitos (Marcha, Combate e Pós-Batalha)

1. **Seleção de Template Militar (`PickMilitaryTemplate`):**
   - Inspeciona `SquadTemplate.From(rec)` diretamente do `GameDatabase`.
   - **Proibido** usar `SpecialSquads` (NPCs únicos já reivindicados que somem ao carregar em 3D), templates `IsUnique`, `IsTrader`, `HasShop`, ou batedores solitários (`expectedMembers <= 1`).
   - Prioriza sempre patrulhas repetíveis com `RoamingMilitary == true` e maior número de guerreiros.
   - Divide expedições maiores em até **10 pelotões de até 16 soldados** marchando juntos (assim templates pequenos como patrulhas Shek de 5 guerreiros somam 40+ guerreiros reais) com teto global de **30 pelotões ativos**.
2. **Navegação sem Loop, Limpeza de Fantasmas e Acompanhamento no Mapa:**
   - Alinha `Squad.HomeCentre`, `Squad.PatrolPoint` e `Platoon.GoingHome = false` com o alvo para evitar que a IA nativa puxe o esquadrão de volta para casa.
   - Segue os waypoints reais da rede de estradas (`Platoon.Route` / `RouteStep`) com passos locais de `550` unidades para o navmesh 3D nunca falhar.
   - Pelotões carregados com `0` soldados vivos (ex.: falha de spawn em penhasco) são limpos/despawnados imediatamente para não deixar bandeiras fantasmas no mapa.
   - A bandeirinha no Mapa-Múndi rastreia a posição 3D ao vivo do **líder (ou primeiro membro vivo)** em `world.Characters.Next`, nunca a posição estática `Squad.Position`.
3. **Prioridade Pós-Batalha (nunca travar em inimigos ou bandidos fingindo de morto/em coma):**
   1. Combater **apenas** inimigos conscientes de pé (`!Unconscious && !Coma && !PlayingDead`), removendo imediatamente o limitador de marcha (`SpeedCaps.Remove("le_march")`) e restaurando velocidade total de combate (`MoveSpeed.Run`). Se **qualquer** membro do esquadrão entrar em combate (inclusive com bandidos na estrada), todo o esquadrão remove o limitador e permanece junto até o fim da luta.
   2. **Execução real (*Coup de Grâce*):** assim que o combate termina, exércitos não-escravagistas executam imediatamente inimigos caídos, em coma ou fingindo de morto (tanto da facção alvo quanto de **bandidos/facções hostis terceiras** com relação `<= -25`) em um raio de `75` unidades (`Medical.Kill`), eliminando travamentos pós-batalha.
   3. Curar aliados desmaiados/feridos (`FirstAidOrder`) e **carregar aliados caídos OU mancando** (`Pickup`): qualquer soldado inconsciente, em coma **ou consciente com perna machucada (`Speed.LegFactor < 0.72`)** é carregado no ombro por um companheiro saudável (`LegFactor >= 0.85`) para não atrasar a coluna.
   4. Facções **escravagistas** (`United Cities`): destacam no máximo **2 guardas** para algemar/escravizar caídos (`CaptureNewSlaves`).
4. **Marcha Militar Sincronizada (em unidades reais do Kenshi: Rastejar=5, Andar~22, Trote/RunCap=55, Sprint=70–120):**
   - Formação em coluna militar 2-a-2 (`MoveCusOrdered` com slots de coluna ao longo do waypoint da estrada) e ritmo de **marcha rápida sem corrida** (`MoveSpeed.Jog` + `SpeedCaps("le_march")` calibrado entre **`30` e `48` u/s** conforme o membro saudável/carregador mais lento).
   - **Coesão elástica (intra-esquadrão e multi-pelotão):**
     - Soldados que abrirem mais de `18` unidades à frente da retaguarda do esquadrão reduzem o passo (`65%`, piso `22` u/s) até a coluna fechar.
     - Pelotões na vanguarda que abrirem mais de `45` unidades (e até `450` u) à frente do pelotão mais atrasado da **mesma expedição** reduzem para marcha cadenciada (`24` u/s) para que todo o exército marche como um único bloco coeso.
     - Retardatários (`> 15` unidades atrás do líder, ex.: após fazer curativo ou levantar um ferido) recebem um leve ajuste (`1.25x`, teto `62` u/s) até reentrarem na formação.

---

## 4. Arrasamento de Cidades (Estilo *The Hub*)

Quando uma cidade é arrasada (`TownRazed`, por bandidos/criminosos ou destruição total):
- Usa `world.Fixtures.CanRuin` + `world.Fixtures.SetRuined(world, key, destroyed: true)` para **destruir fisicamente os prédios** da cidade em 3D.
- **Preserva sempre 1 a 2 prédios intactos:**
  1. Prioridade 1: **1 Bar** (`b.IsBar`).
  2. Prioridade 2: **1 Loja** (`b.IsShop`) — ou, na ausência de bar/loja, 1 casa intacta (`b.CanHouse`).
- Eleva o banditismo regional e envia refugiados/diáspora para cidades neutras/*Playing Tall*.

---

## 5. Economia Dinâmica, IA Estratégica e Diplomacia

- **Economia e Caravanas:** estoques persistentes por cidade (Comida, Medicina, Materiais, Armas/Armaduras, Luxo/Contrabando); consumo contínuo; preços dinâmicos nas lojas via `ITradePriceFilter`; caravanas orientadas por diferença de preço; interceptação reduz moral e qualidade de equipamento da guarnição (`Rusted` → `Masterwork`).
- **IA Estratégica:**
  - *Desespero e Protocolos de Crise:* recuo estratégico, guerra assimétrica/sabotagem, economia de guerra/racionamento, mobilização forçada e mercenários.
  - *Playing Tall* (Tech Hunters, Deadcat): não iniciam conquistas; investem em infraestrutura/qualidade e respondem a provocações com sanções comerciais ou expedições punitivas.
- **Diplomacia Avançada:**
  - *Vassalagem:* grandes impérios não se curvam em bloco; compatibilidade cultural e tabus; *Overextension*; ferramentas de controle (Reféns, Guarnição do Suserano, Alívio Tributário, Contraespionagem).
  - *Falsa Submissão (3 Fases):* Fachada Pública → Preparação Clandestina → Golpe Coordenado (bloqueado por reféns ou descoberto por inspeção).
  - *Unificação:* fusão de blocos políticos após confiança máxima sustentada.
- **Freios Anti-Snowball:** atrito logístico por distância e ambiente hostil, agitação (*Unrest*) sob ocupação estrangeira, *Governance Cap* (fragmentação de bandos saqueadores) e Coalizões de Contenção quando o *Global Threat Index* passa de 70.

---

## 6. UI, Mapa Interativo e Ferramentas de Teste

- **Mapa-Múndi (`M`):**
  - Áreas territoriais coloridas (`icons/territory_disc.png`): Holy Nation = **Laranja**, Shek Kingdom = **Azul**, United Cities = **Dourado**, Tech Hunters = **Verde-água**, Flotsam Ninjas = **Roxo**, Deadcat = **Verde**, Dust Bandits = **Vermelho**, Jogador = **Esmeralda**.
  - Botões na barra do Mapa: **`Territories`** (liga/desliga), **`World Status`** (abre/fecha painel) e **`Reveal Map`** (`Tick = 0`, revela 100% de `TownSites` + `WildSites` + facções mesmo pausado).
- **Painel Nativo `WORLD`:** registrado com chave prefixada `mod:living_ecosystem:living_ecosystem_panel` para compatibilidade com `ModInterface.OpenWindow`; abas `City Status` (dono, cultura, vassalagem, tributo/taxas, guerras, guarnição, unrest, preços e exércitos a caminho), `All Towns` e `Factions`.
- **Pílula Automática:** aparece na HUD ao entrar numa cidade (`Town [Status]`) e abre o painel focado nela ao clicar.
- **Logs e Diagnóstico:** toggles por segmento em `Settings → Mods`, console (`le-log-*`, `le-status`, `le-towns`, `le-factions`, `le-reveal-map`) e exportação completa (`le-log-bundle` / F10).

---

## 7. Orçamento de Performance, FPS e Qualidade

- **Teto global de guerra:** máximo de **6 pelotões de guerra ativos** simultaneamente no mapa (máx. 2 por expedição × 16 soldados) para evitar saturação de GPU em cidades grandes.
- **Cadência de steering 3D:** a cada **30 ticks de `SlowWorld`** somente quando há exércitos ativos.
- **Zero-Allocation Hot Paths (`FPS-1..8`):**
  - Snapshot e `UiMapMarker[]` em cache por referência (`0 bytes/frame`);
  - `FnvStateHasher` struct + `GetTownsSpan()` / `GetFactionsSpan()` (`0 bytes` em `ComputeHash`);
  - `TradePricingHelper` com SIMD `SearchValues<string>` (`0 bytes/query`);
  - `[InterpolatedStringHandler]` em logs desativados + fila assíncrona `ConcurrentQueue` para `log.txt` do host.
- **Empacotamento:** `mod/LivingEcosystem/` deve conter apenas `LivingEcosystem.dll`, `LivingEcosystem.Core.dll` (paridade SHA-256 exata com `bin/Release/net11.0`), `LivingEcosystem.mod` (cabeçalho binário FCS Tipo 16 de 136 bytes), `meitou.json` (`apiVersion: 7`) e `icons/territory_disc.png`.
