using PBSLoaderCommonInterface;

namespace BetterAnimations;

/// <summary>
/// Painel compacto de configuração do BetterAnimations (menu lateral esquerdo via tecla ').
/// </summary>
internal static class BetterAnimationsMenu
{
    static int _activeTab;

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

        var p = Paineis.Criar(modName, "Config", "Configurações");
        p.Largura = 430f;

        p.Abas(
            () => _activeTab,
            i => _activeTab = i,
            () => "Portas",
            () => "Limpadores",
            () => "Câmbio",
            () => "Conservação");

        // -------------------- ABA 0: PORTAS --------------------
        p.Se(() => _activeTab == 0)
            .Chave("Portas pneumáticas", () => doors.Enabled, v => doors.Enabled = v)
            .Abas(
                () => doors.Style == EstiloPorta.Forte ? 1 : 0,
                i => doors.Style = i == 1 ? EstiloPorta.Forte : EstiloPorta.Suave,
                () => "Suave",
                () => "Forte")
            .Secao("Velocidade")
            .Faixa("Folha 1", () => doors.Leaf1Speed, v => doors.Leaf1Speed = v, 0.3f, 2.5f, 0.05f, "0.00'x'")
            .CampoNumero("Folha 1", () => doors.Leaf1Speed, v => doors.Leaf1Speed = v, "0.00", null, 0.3f, 2.5f)
            .Faixa("Folha 2", () => doors.Leaf2Speed, v => doors.Leaf2Speed = v, 0.3f, 2.5f, 0.05f, "0.00'x'")
            .CampoNumero("Folha 2", () => doors.Leaf2Speed, v => doors.Leaf2Speed = v, "0.00", null, 0.3f, 2.5f)
            .Botoes(("Restaurar padrão", () =>
            {
                doors.Enabled = true;
                doors.Style = EstiloPorta.Suave;
                doors.Leaf1Speed = 1.0f;
                doors.Leaf2Speed = 1.0f;
            }))
            .FimSe();

        // -------------------- ABA 1: LIMPADORES --------------------
        p.Se(() => _activeTab == 1)
            .Chave("Limpadores em pêndulo", () => wipers.Enabled, v => wipers.Enabled = v)
            .Faixa("Velocidade", () => wipers.Speed, v => wipers.Speed = v, 0.3f, 2.5f, 0.05f, "0.00'x'")
            .CampoNumero("Velocidade", () => wipers.Speed, v => wipers.Speed = v, "0.00", null, 0.3f, 2.5f)
            .Botoes(("Restaurar padrão", () =>
            {
                wipers.Enabled = true;
                wipers.Speed = 1.0f;
            }))
            .FimSe();

        // -------------------- ABA 2: CÂMBIO E PAINEL --------------------
        p.Se(() => _activeTab == 2)
            .Chave("Alavanca de marcha suave", () => gearLever.Enabled, v => gearLever.Enabled = v)
            .Abas(
                () => gearLever.Style == EstiloMarcha.Forte ? 1 : 0,
                i => gearLever.Style = i == 1 ? EstiloMarcha.Forte : EstiloMarcha.Suave,
                () => "Suave",
                () => "Forte")
            .Faixa("Resistência", () => gearLever.Resistance, v => gearLever.Resistance = v, 0f, 1f, 0.05f, "0.00")
            .CampoNumero("Resistência", () => gearLever.Resistance, v => gearLever.Resistance = v, "0.00", null, 0f, 1f)
            .Chave("Painel, controles e janelas", () => panelControls.Enabled, v => panelControls.Enabled = v)
            .Botoes(("Restaurar padrão", () =>
            {
                gearLever.Enabled = true;
                gearLever.Style = EstiloMarcha.Suave;
                gearLever.Resistance = 0.75f;
                panelControls.Enabled = true;
            }))
            .FimSe();

        // -------------------- ABA 3: CONSERVAÇÃO --------------------
        p.Se(() => _activeTab == 3)
            .Chave("Conservação e vibração", () => vibration.Enabled, v => vibration.Enabled = v)
            .Abas(
                () => (int)vibration.CurrentPreset,
                i => vibration.ApplyPreset((EstadoConservacao)i),
                () => "Novo",
                () => "Seminovo",
                () => "Usado",
                () => "Desgastado",
                () => "Sucata")
            .Faixa("Desgaste", () => vibration.Wear * 100f, v => vibration.Wear = v / 100f, 0f, 100f, 1f, "0'%'")
            .CampoNumero("Desgaste (%)", () => vibration.Wear * 100f, v => vibration.Wear = v / 100f, "0", null, 0f, 100f)
            .Faixa("Intensidade", () => vibration.Intensity, v => vibration.Intensity = v, 0.2f, 2.0f, 0.05f, "0.00'x'")
            .CampoNumero("Intensidade", () => vibration.Intensity, v => vibration.Intensity = v, "0.00", null, 0.2f, 2.0f)
            .Secao("Componentes")
            .Chave("Volante e coluna", () => vibration.SteeringEnabled, v => vibration.SteeringEnabled = v)
            .Chave("Folga na direção", () => vibration.SteeringPlayEnabled, v => vibration.SteeringPlayEnabled = v)
            .Chave("Bancos, catraca, retrovisores e cofre", () => vibration.InteriorEnabled, v => vibration.InteriorEnabled = v)
            .Chave("Assoalho, balaústres e portas", () => vibration.BodyFlexEnabled, v => vibration.BodyFlexEnabled = v)
            .Chave("Parachoques frouxos", () => vibration.BumpersEnabled, v => vibration.BumpersEnabled = v)
            .Botoes(("Restaurar padrão", () =>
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
