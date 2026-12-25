using System.Globalization;
using PBSLoaderCommonInterface;

namespace BetterAnimations;

/// <summary>
/// Painel amigável e intuitivo do BetterAnimations usando a API nativa da PBSLoaderCommonInterface
/// (mesma identidade visual: cartões escuros, faixa de acento, tipografia, abas, sliders e campos numéricos).
/// Aparece no menu lateral esquerdo (tecla ') em Mods -> BetterAnimations e na tela Opções dos mods.
/// </summary>
internal static class BetterAnimationsMenu
{
    static int _activeTab;
    static float _cachedWiperSpeed = -1f;
    static string _cachedWiperText = "";
    static float _cachedPlayDeg = -1f;
    static EstadoConservacao _cachedPlayPreset;
    static string _cachedPlayText = "";

    internal static void Register(
        string modName,
        SmoothDoors doors,
        SmoothWipers wipers,
        SmoothGearLever gearLever,
        SmoothPanelControls panelControls,
        ChassisVibration vibration)
    {
        PainelMods.Nome(modName, "BetterAnimations");
        PainelMods.Faixa(modName, "VelocidadePortaFolha1", 0.3f, 2.5f, 0.05f);
        PainelMods.Faixa(modName, "VelocidadePortaFolha2", 0.3f, 2.5f, 0.05f);
        PainelMods.Faixa(modName, "VelocidadeLimpador", 0.3f, 2.5f, 0.05f);
        PainelMods.Faixa(modName, "ResistenciaMarcha", 0f, 1f, 0.05f);
        PainelMods.Faixa(modName, "DesgasteConservacao", 0f, 1f, 0.02f);
        PainelMods.Faixa(modName, "IntensidadeVibracao", 0.2f, 2.0f, 0.05f);

        var p = Paineis.Criar(modName, "Config", "Configurar animações");
        p.Largura = 520f;

        p.Abas(
            () => _activeTab,
            i => _activeTab = i,
            () => "Portas",
            () => "Limpadores",
            () => "Câmbio",
            () => "Conservação");

        // -------------------- ABA 0: PORTAS --------------------
        p.Se(() => _activeTab == 0)
            .Secao("Física das portas")
            .Chave(
                "Portas com peso pneumático",
                () => doors.Enabled,
                v => doors.Enabled = v,
                "Inércia na partida e amortecimento pneumático no fim do curso.")
            .Secao("Estilo no batente")
            .Abas(
                () => doors.Style == EstiloPorta.Forte ? 1 : 0,
                i => doors.Style = i == 1 ? EstiloPorta.Forte : EstiloPorta.Suave,
                () => "Suave",
                () => "Forte (batida + quique)")
            .Texto(() => doors.Style == EstiloPorta.Forte
                ? "Forte: maior pressão pneumática, chega embalada e dá uma batida com quique no batente."
                : "Suave: desaceleração progressiva e fechamento macio sem batida.")
            .Secao("Velocidade independente das folhas")
            .Faixa("Folha 1", () => doors.Leaf1Speed, v => doors.Leaf1Speed = v, 0.3f, 2.5f, 0.05f, "0.00'x'")
            .CampoNumero("Valor exato — Folha 1", () => doors.Leaf1Speed, v => doors.Leaf1Speed = v, "0.00",
                "Multiplicador sobre a velocidade do script do mod (0.30 a 2.50).", 0.3f, 2.5f)
            .Faixa("Folha 2", () => doors.Leaf2Speed, v => doors.Leaf2Speed = v, 0.3f, 2.5f, 0.05f, "0.00'x'")
            .CampoNumero("Valor exato — Folha 2", () => doors.Leaf2Speed, v => doors.Leaf2Speed = v, "0.00",
                "Multiplicador independente para a segunda folha (0.30 a 2.50).", 0.3f, 2.5f)
            .Botoes(("Restaurar padrão das portas", () =>
            {
                doors.Enabled = true;
                doors.Style = EstiloPorta.Suave;
                doors.Leaf1Speed = 1.0f;
                doors.Leaf2Speed = 1.0f;
            }))
            .FimSe();

        // -------------------- ABA 1: LIMPADORES --------------------
        p.Se(() => _activeTab == 1)
            .Secao("Física de pêndulo")
            .Chave(
                "Limpadores com peso e inércia",
                () => wipers.Enabled,
                v => wipers.Enabled = v,
                "Movimento não-linear em pêndulo: desacelera nos extremos, embala no meio e estaciona suave.")
            .Secao("Velocidade dos limpadores")
            .Faixa("Velocidade", () => wipers.Speed, v => wipers.Speed = v, 0.3f, 2.5f, 0.05f, "0.00'x'")
            .CampoNumero("Valor exato — Velocidade", () => wipers.Speed, v => wipers.Speed = v, "0.00",
                "Digite a velocidade desejada entre 0.30 e 2.50 (padrão 1.00).", 0.3f, 2.5f)
            .Texto(() =>
            {
                float s = wipers.Speed;
                if (System.Math.Abs(s - _cachedWiperSpeed) > 0.001f)
                {
                    _cachedWiperSpeed = s;
                    float normalSec = 6.283185f / (SmoothWipers.NormalOmega * s);
                    float normalPause = SmoothWipers.NormalPause / s;
                    float fastSec = 6.283185f / (SmoothWipers.FastOmega * s);
                    float fastPause = SmoothWipers.FastPause / s;
                    _cachedWiperText = string.Format(
                        CultureInfo.InvariantCulture,
                        "Normal: ~{0:0.0}s + pausa {1:0.00}s · Rápido: ~{2:0.0}s + pausa {3:0.00}s",
                        normalSec,
                        normalPause,
                        fastSec,
                        fastPause);
                }
                return _cachedWiperText;
            })
            .Botoes(("Restaurar padrão dos limpadores", () =>
            {
                wipers.Enabled = true;
                wipers.Speed = 1.0f;
            }))
            .FimSe();

        // -------------------- ABA 2: CÂMBIO E PAINEL --------------------
        p.Se(() => _activeTab == 2)
            .Secao("Câmbio manual")
            .Chave(
                "Alavanca de marcha suave",
                () => gearLever.Enabled,
                v => gearLever.Enabled = v,
                "Transição em padrão H sincronizada com o engate no simulador.")
            .Secao("Estilo do engate")
            .Abas(
                () => gearLever.Style == EstiloMarcha.Forte ? 1 : 0,
                i => gearLever.Style = i == 1 ? EstiloMarcha.Forte : EstiloMarcha.Suave,
                () => "Suave",
                () => "Forte (batida seca)")
            .Texto(() => gearLever.Style == EstiloMarcha.Forte
                ? "Forte: pancada seca entrando na resistência, espera firme no sincronizador e segunda pancada seca no batente."
                : "Suave: desaceleração progressiva e assento macio ao entrar na marcha.")
            .Faixa("Resistência (dureza)", () => gearLever.Resistance, v => gearLever.Resistance = v, 0f, 1f, 0.05f, "0.00")
            .CampoNumero("Valor exato — Resistência", () => gearLever.Resistance, v => gearLever.Resistance = v, "0.00",
                "0.00 = leve · 0.75 = pesado padrão · 1.00 = bem duro no sincronizador.", 0f, 1f)
            .Secao("Painel, controles e janelas")
            .Chave(
                "Controles do painel e janelas suaves",
                () => panelControls.Enabled,
                v => panelControls.Enabled = v,
                "Suaviza seta, faróis, freio de mão, pinos de porta, botões ON/OFF, para-sol, tampões e janelas.")
            .Botoes(("Restaurar padrão de câmbio e painel", () =>
            {
                gearLever.Enabled = true;
                gearLever.Style = EstiloMarcha.Suave;
                gearLever.Resistance = 0.75f;
                panelControls.Enabled = true;
            }))
            .FimSe();

        // -------------------- ABA 3: CONSERVAÇÃO E VIBRAÇÃO --------------------
        p.Se(() => _activeTab == 3)
            .Secao("Estado de conservação do ônibus")
            .Chave(
                "Vibração mecânica e conservação",
                () => vibration.Enabled,
                v => vibration.Enabled = v,
                "Reage à suspensão real de cada roda, buracos, desníveis e RPM do motor diesel (sem mexer na câmera).")
            .Abas(
                () => (int)vibration.CurrentPreset,
                i => vibration.ApplyPreset((EstadoConservacao)i),
                () => "Novo",
                () => "Seminovo",
                () => "Usado",
                () => "Desgastado",
                () => "Sucata")
            .Texto(() => ChassisVibration.DescribePreset(vibration.CurrentPreset))
            .Faixa("Desgaste", () => vibration.Wear * 100f, v => vibration.Wear = v / 100f, 0f, 100f, 1f, "0'%'")
            .CampoNumero("Valor exato — Desgaste (%)", () => vibration.Wear * 100f, v => vibration.Wear = v / 100f, "0",
                "0% = Novo · 52% = Usado · 78% = Desgastado · 100% = Sucata.", 0f, 100f)
            .Faixa("Intensidade geral", () => vibration.Intensity, v => vibration.Intensity = v, 0.2f, 2.0f, 0.05f, "0.00'x'")
            .CampoNumero("Valor exato — Intensidade", () => vibration.Intensity, v => vibration.Intensity = v, "0.00",
                "Multiplicador de amplitude (0.20 a 2.00, padrão 1.00).", 0.2f, 2.0f)
            .Secao("Componentes afetados")
            .Chave(
                "Volante e coluna de direção",
                () => vibration.SteeringEnabled,
                v => vibration.SteeringEnabled = v,
                "Tranco em buracos, tremor na lenta e jogo na coluna de direção.")
            .Chave(
                "Folga real na caixa de direção",
                () => vibration.SteeringPlayEnabled,
                v => vibration.SteeringPlayEnabled = v,
                "Volante gira em falso antes de virar as rodas (histerese real: 0° no Novo até ~90° em Sucata).")
            .Texto(() =>
            {
                if (!vibration.SteeringPlayEnabled || !vibration.Enabled)
                    return "Folga na caixa de direção: desativada.";
                float deg = vibration.CurrentSteeringPlayDegrees;
                var preset = vibration.CurrentPreset;
                if (System.Math.Abs(deg - _cachedPlayDeg) > 0.05f || preset != _cachedPlayPreset)
                {
                    _cachedPlayDeg = deg;
                    _cachedPlayPreset = preset;
                    _cachedPlayText = string.Format(CultureInfo.InvariantCulture, "Folga atual na direção: ~{0:0}° em falso ({1})", deg, preset);
                }
                return _cachedPlayText;
            })
            .Chave(
                "Bancos, catraca, retrovisores, cofre e alavanca",
                () => vibration.InteriorEnabled,
                v => vibration.InteriorEnabled = v,
                "Bancos (bases fixas), catraca lateral, retrovisores internos/externos + braços, cofre, painel e alavanca.")
            .Chave(
                "Torção da carroceria e chacoalho das portas",
                () => vibration.BodyFlexEnabled,
                v => vibration.BodyFlexEnabled = v,
                "Torção elástica nos balaústres ancorados com suspensão/curvas e portas batendo no eixo.")
            .Chave(
                "Parachoques e ponteiras frouxos (Desgastado / Sucata)",
                () => vibration.BumpersEnabled,
                v => vibration.BumpersEnabled = v,
                "No desgaste alto, parachoques e ponteiras ficam levemente caídos e balançam em buracos e curvas.")
            .Texto(() => vibration.GetDetectedSummary())
            .Botoes(("Restaurar padrão de conservação", () =>
            {
                vibration.Enabled = true;
                vibration.ApplyPreset(EstadoConservacao.Usado);
                vibration.Intensity = 1.0f;
                vibration.SteeringEnabled = true;
                vibration.SteeringPlayEnabled = true;
                vibration.InteriorEnabled = true;
                vibration.BodyFlexEnabled = true;
                vibration.BumpersEnabled = true;
            }))
            .FimSe();
    }
}
