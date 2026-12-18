namespace NetworkAnalyzer;

public sealed class RouterFinding
{
    /// <summary>ok | info | warning | problem</summary>
    public string Severity { get; set; } = "info";
    public string Text { get; set; } = "";
}

public sealed class Proposal
{
    public string Change { get; set; } = "";
    public string Justification { get; set; } = "";
    public string Rollback { get; set; } = "";
}

public sealed class RouterAnalysis
{
    public List<RouterFinding> Findings { get; set; } = new();
    public List<Proposal> Proposals { get; set; } = new();
    public List<string> Protocol { get; set; } = new();
    public string DocUrl { get; set; } = "";
    public string Reminder { get; set; } = "";
}

/// <summary>
/// Analysis of the router's QoS configuration from a MANUAL entry (or attached screenshots).
/// Why no automatic access: TP-Link does not document an API common to all models; the admin page varies with model, hardware
/// version and firmware. Logging in would also require the router password. This application therefore never asks for it,
/// never connects to the router and changes NO setting: it shows PROPOSED changes with justification and rollback.
/// Important distinction: "priority" QoS (prioritised devices/applications) does not manage the line's queue; queue management
/// (SQM: fq_codel/CAKE…) or a rate limit just under the real speed does. Never assume your model has SQM: check the official
/// documentation of the model.
/// </summary>
public static class RouterQos
{
    /// <summary>qos_type values stored in the settings.</summary>
    public static readonly string[] QosTypes = { "unknown", "priority", "bandwidth_limit", "sqm" };
    public const string DocUrl = "https://www.tp-link.com/en/support/";
    const int ProtocolSteps = 6;

    static string G(double x) => x.ToString("0.######", Loc.Fmt);
    static string F0(double x) => x.ToString("0", Loc.Fmt);
    /// <summary>English templates open with the direction ("Download limit"); the French ones put it after "Limite", in lower case.</summary>
    static string Cap(string s) => s.Length == 0 || Loc.Lang != "en" ? s : char.ToUpperInvariant(s[0]) + s[1..];
    static string Dir(string d) => Loc.T("dir." + d);

    /// <summary>A limit at or above this share of the measured throughput limits nothing: Check reports it and Propose offers a lower one.</summary>
    const double NoEffectRatio = 1.1;

    public static double? ToMbps(double? value, string? unit)
    {
        if (value is null) return null;
        // "Kbit/s", "Mb/s", " mbps " … all mean the same thing
        var raw = (unit ?? "Mbps").Trim().Replace(" ", "");
        bool bytes = raw.EndsWith("B/s", StringComparison.Ordinal) || raw.EndsWith("Bps", StringComparison.Ordinal);  // a capital B is bytes: "MB/s" is 8 × "Mb/s"
        var u = raw.ToLowerInvariant().Replace("bit/s", "bps").Replace("b/s", "bps");
        double? mbps = u switch
        {
            "kbps" => value * 0.001,
            "mbps" => value,
            "gbps" => value * 1000.0,
            _ => null,
        };
        return bytes ? mbps * 8 : mbps;
    }

    public static (double? Down, double? Up) Limits(RouterConfig r) => (ToMbps(r.LimitDown, r.Unit), ToMbps(r.LimitUp, r.Unit));

    static readonly string[] AlwaysWords = { "always", "toujours", "unlimited", "illimitee", "illimitée", "illimite", "illimité", "permanent", "permanente", "∞" };

    /// <summary>Configuration ↔ measurements comparison.</summary>
    public static List<RouterFinding> Check(RouterConfig? r, (double? Down, double? Up) meas, AppConfig cfg, double worstDelta)
    {
        var o = new List<RouterFinding>();
        if (r is null) return o;
        void Add(string sev, string txt) => o.Add(new RouterFinding { Severity = sev, Text = txt });
        var qos = r.QosEnabled;
        var typ = r.QosType;
        var (ld, lu) = Limits(r);
        // a unit we cannot read would silently drop the limit from every check below: say so
        if ((r.LimitDown.HasValue || r.LimitUp.HasValue) && ToMbps(1, r.Unit) is null) Add("info", Loc.T("router.unit_unknown", r.Unit));
        if (qos is null) Add("info", Loc.T("router.qos_unknown"));
        else if (qos == false)
        {
            if (worstDelta >= 30) Add("warning", Loc.T("router.qos_off_bloat", F0(worstDelta)));
        }
        else
        {
            if (typ == "priority" && worstDelta >= 30) Add("warning", Loc.T("router.priority_bloat"));
            if (typ == "unknown") Add("info", Loc.T("router.type_unknown"));
        }
        foreach (var (lim, m, dir, plan) in new[] { (ld, meas.Down, "down", cfg.PlanDownMbps), (lu, meas.Up, "up", cfg.PlanUpMbps) })
        {
            if (lim is null) continue;
            double? refv = m is > 0 ? m : plan;
            if (refv is null or 0) continue;
            double l = lim.Value, rf = refv.Value, ratio = l / rf;
            var src = Loc.T(m is > 0 ? "router.src.measured" : "router.src.plan");
            var d = Dir(dir);
            if ((ratio >= 800 && ratio <= 1200) || (ratio >= 0.0008 && ratio <= 0.0012))
                Add("problem", Loc.T("router.limit_unit", Cap(d), G(l), G(ratio), src, F0(rf)));
            else if (m is > 0 && m > 1.15 * l)  // measured above the limit: it does not apply, whether QoS is on, off or unknown
                Add("problem", Loc.T("router.limit_exceeded", Loc.T("dir." + dir + ".m"), F0(m.Value), G(l)));
            else if (ratio >= NoEffectRatio)
                Add(worstDelta >= 30 ? "warning" : "info", Loc.T("router.limit_noeffect", Cap(d), G(l), src, F0(rf)));
            else if (qos != true)  // saved but not known to be applied: the numbers can be compared, their effect on the traffic cannot be claimed
                Add("info", Loc.T("router.limit_unapplied", Cap(d), G(l), F0(ratio * 100), src, Loc.T(qos == false ? "router.qos_state.off" : "router.qos_state.unknown")));
            else if (m is > 0 && plan is > 0 && l < 0.5 * plan.Value)   // with a measure the ratio is ≈ 1 by construction: the plan is the reference that shows a limit set far too low
                Add("warning", Loc.T("router.limit_toolow_plan", Cap(d), G(l), G(plan.Value), F0(m.Value)));
            else if (ratio < 0.5)
                Add("warning", Loc.T("router.limit_toolow", Cap(d), G(l), src, F0(rf)));
            else if (ratio < 0.85)
                Add("info", Loc.T("router.limit_below", Cap(d), G(l), F0(ratio * 100), src));
            else
                Add("ok", Loc.T("router.limit_ok", Cap(d), G(l), src, F0(rf), F0(ratio * 100)));
        }
        foreach (var rule in r.BandwidthRules)
        {
            if ((rule.Down.HasValue || rule.Up.HasValue) && ToMbps(1, rule.Unit ?? r.Unit) is null) Add("info", Loc.T("router.unit_unknown", rule.Unit ?? r.Unit));
            foreach (var (val, m, dir) in new[] { (rule.Down, meas.Down, "down"), (rule.Up, meas.Up, "up") })
            {
                var lim = ToMbps(val, rule.Unit ?? r.Unit);
                if (lim is not null && m is > 0 && lim < 0.5 * m)
                    Add("warning", Loc.T("router.rule_low", string.IsNullOrEmpty(rule.Name) ? "?" : rule.Name, Dir(dir), G(lim.Value), F0(m.Value)));
            }
        }
        foreach (var d in r.PriorityDevices)
        {
            var dur = (d.Duration ?? "").Trim().ToLowerInvariant();
            if (dur.Length > 0 && !AlwaysWords.Contains(dur))
                Add("info", Loc.T("router.priority_temp", string.IsNullOrEmpty(d.Name) ? "?" : d.Name, d.Duration));
        }
        if (string.IsNullOrEmpty(r.SqmAvailable) || r.SqmAvailable == "unknown")
            if (typ != "sqm") Add("info", Loc.T("router.sqm_unknown"));
        return o;
    }

    /// <summary>PROPOSED changes (never applied) with justification and rollback.</summary>
    public static List<Proposal> Propose(RouterConfig? r, (double? Down, double? Up) meas, double worstDelta, AppConfig? cfg = null)
    {
        var props = new List<Proposal>();
        if (r is null) return props;
        var (ld, lu) = Limits(r);
        bool qosOnProposed = false;
        foreach (var (lim, m, dir, cur, plan) in new[] { (ld, meas.Down, "down", r.LimitDown, cfg?.PlanDownMbps), (lu, meas.Up, "up", r.LimitUp, cfg?.PlanUpMbps) })
        {
            // the same reference as Check: the measured speed, else the advertised plan
            bool measured = m is > 0;
            double? refv = measured ? m : plan;
            if (refv is null or 0 || worstDelta < 30) continue;
            // two decimals below 10 Mbps (0.5 Mbps upstream gives 0.46, not 0), whole numbers above
            double Fit(double v) => Math.Round(v, v < 10 ? 2 : 0, MidpointRounding.ToEven);
            var target = Fit(refv.Value * 0.92);
            if (target <= 0) continue;   // a line this slow has no sensible limit to propose, and "0" may block it or switch the limit off
            if (lim is null || lim >= NoEffectRatio * refv)
            {
                var now = cur.HasValue ? $"{G(cur.Value)} {r.Unit ?? "Mbps"}" : Loc.T("router.prop.none_set");
                props.Add(new Proposal
                {
                    Change = Loc.T(measured ? "router.prop.limit" : "router.prop.limit_plan", Dir(dir), G(target), G(Fit(refv.Value))),
                    Justification = Loc.T("router.prop.limit_why", F0(worstDelta), now),
                    Rollback = Loc.T("router.prop.limit_back", now),
                });
            }
            else if (r.QosEnabled == false && !qosOnProposed)
            {
                // a sensible limit is already entered but the QoS is off: enabling it is the change, not a new limit
                qosOnProposed = true;
                props.Add(new Proposal { Change = Loc.T("router.prop.qos_on", Dir(dir), G(lim.Value)), Justification = Loc.T("router.prop.qos_on_why", F0(worstDelta)), Rollback = Loc.T("router.prop.qos_on_back") });
            }
        }
        if (worstDelta >= 30 && r.QosType != "sqm" && r.SqmAvailable != "no")  // the model has none: do not advise enabling it
        {
            // "prioritisation alone" only makes sense when prioritisation is what is configured
            var why = r.QosEnabled == true && r.QosType == "priority" ? Loc.T("router.prop.sqm_why") : Loc.T("router.prop.sqm_why_generic", F0(worstDelta));
            props.Add(new Proposal { Change = Loc.T("router.prop.sqm"), Justification = why, Rollback = Loc.T("router.prop.sqm_back") });
        }
        return props;
    }

    public static RouterAnalysis Analysis(RouterConfig? r, (double? Down, double? Up) meas, AppConfig cfg, double worstDelta) => new()
    {
        Findings = Check(r, meas, cfg, worstDelta), Proposals = Propose(r, meas, worstDelta, cfg), Protocol = Loc.List("router.protocol", ProtocolSteps),
        DocUrl = Loc.T("router.doc_url"), Reminder = Loc.T("router.reminder"),
    };
}

public static partial class Loc
{
    static void RegisterRouter()
    {
        Add("dir.down", "download", "descendante");   // feminine: "limite descendante"
        Add("dir.up", "upload", "montante");
        Add("dir.down.m", "download", "descendant");  // masculine: "débit descendant"
        Add("dir.up.m", "upload", "montant");
        Add("router.src.measured", "measured throughput", "débit mesuré");
        Add("router.src.plan", "advertised speed", "débit annoncé");
        Add("router.doc_url", "https://www.tp-link.com/en/support/", "https://www.tp-link.com/fr/support/");
        Add("router.reminder", "No setting is changed by the application. Apply one change at a time yourself.", "Aucun réglage n'est modifié par l'application. Appliquez vous-même un changement à la fois.");
        Add("router.qos_unknown", "QoS state unknown: read it in the router interface.", "État de la QoS inconnu : à relever dans l'interface du routeur.");
        Add("router.qos_off_bloat", "QoS disabled while latency rises by {0} ms under load: no limit or queue management protects latency.", "QoS désactivée alors que la latence monte de {0} ms sous charge : aucune limite ni gestion de file ne protège la latence.");
        Add("router.priority_bloat", "The enabled QoS is priority-based: it does not remove the line's queue, which is consistent with the latency increase measured under load.", "La QoS activée est de type priorisation : elle ne supprime pas la file d'attente de la ligne, ce qui est compatible avec la hausse de latence mesurée sous charge.");
        Add("router.type_unknown", "QoS type unknown (priority, rate limit or SQM?): specify it, the conclusion depends on it.", "Type de QoS inconnu (priorisation, limite de débit ou SQM ?) : précisez-le, la conclusion en dépend.");
        Add("router.unit_unknown", "Unrecognised unit '{0}' (Kbps, Mbps or Gbps expected): the limits entered with it were not checked.", "Unité « {0} » non reconnue (Kbps, Mbps ou Gbps attendus) : les limites saisies avec cette unité n'ont pas été vérifiées.");
        Add("router.limit_unit", "{0} limit ({1} Mbps) ≈ ×{2} of the {3} ({4} Mbps): Kbps/Mbps unit mix-up likely in the entry or in the router.", "Limite {0} ({1} Mbps) ≈ ×{2} du {3} ({4} Mbps) : confusion d'unité Kbps/Mbps probable dans la saisie ou dans le routeur.");
        Add("router.limit_exceeded", "Measured {0} throughput ({1} Mbps) EXCEEDS the configured limit ({2} Mbps): the limit does not apply to this flow (QoS inactive, per-device limit, wrong unit…).", "Débit {0} mesuré ({1} Mbps) DÉPASSE la limite configurée ({2} Mbps) : la limite ne s'applique pas à ce flux (QoS inactive, limite par appareil, mauvaise unité…).");
        Add("router.limit_noeffect", "{0} limit ({1} Mbps) above the {2} ({3} Mbps): it limits nothing, the queue stays in the modem/line.", "Limite {0} ({1} Mbps) supérieure au {2} ({3} Mbps) : elle ne limite rien, la file d'attente reste dans le modem/la ligne.");
        Add("router.limit_toolow", "{0} limit ({1} Mbps) far below the {2} ({3} Mbps): needlessly throttles the connection.", "Limite {0} ({1} Mbps) très inférieure au {2} ({3} Mbps) : bride inutilement la connexion.");
        Add("router.limit_toolow_plan", "{0} limit ({1} Mbps) far below the advertised plan speed ({2} Mbps), and the measured throughput ({3} Mbps) stays at it: the router caps the connection well under what the plan provides.", "Limite {0} ({1} Mbps) très inférieure au débit annoncé ({2} Mbps), et le débit mesuré ({3} Mbps) s'y tient : le routeur bride la connexion bien en dessous de ce que l'abonnement fournit.");
        Add("router.prop.qos_on", "Enable the QoS in the router: the {0} limit already entered ({1} Mbps) is then applied.", "Activer la QoS dans le routeur : la limite {0} déjà saisie ({1} Mbps) sera alors appliquée.");
        Add("router.prop.qos_on_why", "Latency rises by {0} ms under load while the QoS is off: the saved limit protects nothing as long as it is not applied.", "La latence monte de {0} ms en charge alors que la QoS est désactivée : la limite enregistrée ne protège rien tant qu'elle n'est pas appliquée.");
        Add("router.prop.qos_on_back", "Disable the QoS again and rerun the test to compare.", "Désactiver de nouveau la QoS et refaire le test pour comparer.");
        Add("router.limit_below","{0} limit ({1} Mbps) at {2}% of the {3}: acceptable if the goal is to keep the queue empty, at the cost of throughput.", "Limite {0} ({1} Mbps) à {2} % du {3} : acceptable si l'objectif est de garder la file vide, au prix de débit.");
        Add("router.limit_unapplied", "{0} limit ({1} Mbps) saved at {2}% of the {3}, but QoS is {4}: whether it is applied is not established, so nothing is concluded about its effect.", "Limite {0} ({1} Mbps) enregistrée à {2} % du {3}, mais la QoS est {4} : son application n'est pas établie, aucune conclusion sur son effet.");
        Add("router.qos_state.off", "off", "désactivée");
        Add("router.qos_state.unknown", "unknown", "inconnue");
        Add("router.limit_ok","{0} limit ({1} Mbps) consistent with the {2} ({3} Mbps): {4}%.", "Limite {0} ({1} Mbps) cohérente avec le {2} ({3} Mbps) : {4} %.");
        Add("router.rule_low", "Bandwidth rule \"{0}\": {1} limit {2} Mbps, far below the measured throughput ({3} Mbps). If this rule applies to your PC (or its address range), it throttles it; check which devices it applies to.", "Règle de bande passante « {0} » : limite {1} {2} Mbps, très inférieure au débit mesuré ({3} Mbps). Si cette règle s'applique à votre PC (ou à sa plage d'adresses), elle le bride ; vérifiez à quels appareils elle s'applique.");
        Add("router.priority_temp", "Priority of \"{0}\" limited to {1}: if the lag episode happened after it expired, the device was no longer prioritised.", "Priorité de « {0} » limitée à {1} : si l'épisode de lag a eu lieu après expiration, l'appareil n'était plus prioritaire.");
        Add("router.sqm_unknown", "SQM on your model: unknown. Check the official documentation (model + hardware version + firmware) before assuming it.", "Présence de SQM sur votre modèle : inconnue. À vérifier dans la documentation officielle (modèle + version matérielle + firmware) avant de la supposer.");
        Add("router.prop.none_set", "no limit entered", "aucune limite saisie");
        Add("router.prop.limit", "Set the {0} limit to about {1} Mbps (≈ 92% of the measured sustained throughput, {2} Mbps).", "Régler la limite {0} à environ {1} Mbps (≈ 92 % du débit soutenu mesuré, {2} Mbps).");
        Add("router.prop.limit_plan", "Set the {0} limit to about {1} Mbps (≈ 92% of the advertised plan speed, {2} Mbps; no speed measured in this direction yet: run the saturation test to refine it).", "Régler la limite {0} à environ {1} Mbps (≈ 92 % du débit annoncé, {2} Mbps ; aucun débit mesuré dans ce sens pour l'instant : lancez le test de saturation pour l'affiner).");
        Add("router.prop.limit_why", "Latency rises by {0} ms under load; a limit just under the real throughput may move the queue from the modem to the router, if the router shapes and manages its queue (not every router does, and a deep queue keeps latency high). Run the same test again after the change to check. Current value: {1}.", "La latence monte de {0} ms sous charge ; une limite juste sous le débit réel peut déplacer la file d'attente du modem vers le routeur, si celui-ci met en forme et gère sa file (ce n'est pas le cas de tous, et une file profonde garde la latence élevée). Relancez le même test après le changement pour le vérifier. Valeur actuelle : {1}.");
        Add("router.prop.limit_back", "Restore the current value ({0}) or disable the limit, save, then rerun the test.", "Remettre la valeur actuelle ({0}) ou désactiver la limite, enregistrer, puis refaire le test.");
        Add("router.prop.sqm", "Check in your model's official documentation whether queue management (SQM / Smart Queue) exists; enable it only if documented.", "Vérifier dans la documentation officielle de votre modèle si une gestion de file (SQM / Smart Queue) existe ; ne l'activer que si elle est documentée.");
        Add("router.prop.sqm_why", "Prioritisation alone does not fix the line's queue.", "La priorisation seule ne corrige pas la file d'attente de la ligne.");
        Add("router.prop.sqm_why_generic", "Latency rises by {0} ms under load: the line's queue is not controlled where it forms, which queue management (SQM) addresses directly.", "La latence monte de {0} ms en charge : la file d'attente de la ligne n'est pas maîtrisée là où elle se forme, ce que la gestion de file (SQM) traite directement.");
        Add("router.prop.sqm_back", "Disable the option and restore the settings noted before the change.", "Désactiver l'option et restaurer les réglages notés avant le changement.");
        Add("router.protocol.1", "Same conditions for every measurement: same computer, preferably on Ethernet, same applications closed, same time of day (evening and morning are not comparable).", "Même condition à chaque mesure : même ordinateur, de préférence en Ethernet, mêmes applications fermées, même plage horaire (le soir et la matinée ne sont pas comparables).");
        Add("router.protocol.2", "Run 3 saturation tests BEFORE (label \"before …\") without changing anything between them.", "Faire 3 tests de saturation AVANT (libellé « avant … ») sans rien changer entre les trois.");
        Add("router.protocol.3", "Change ONE router setting only (note the old value and unit, screenshot before/after). Reboot only if the manufacturer says so.", "Changer UN SEUL réglage du routeur (noter l'ancienne valeur et l'unité, capture d'écran avant/après). Redémarrer seulement si le constructeur le demande.");
        Add("router.protocol.4", "Run 3 identical tests AFTER (label \"after …\"), at the same time of day as the first ones.", "Faire 3 tests identiques APRÈS (libellé « après … »), à la même heure que les premiers.");
        Add("router.protocol.5", "History › tick the 3 \"before\" in group A and the 3 \"after\" in group B › Compare. A change is kept only if it exceeds the variability between repetitions.", "Historique › cocher les 3 « avant » dans le groupe A et les 3 « après » dans le groupe B › Comparer. Un changement n'est retenu que s'il dépasse la variabilité entre les répétitions.");
        Add("router.protocol.6", "If there is no clear improvement: go back to the old value (rollback) before trying anything else.", "Si aucune amélioration nette : revenir à l'ancienne valeur (retour arrière) avant d'essayer autre chose.");
    }
}
