using System.Globalization;

namespace NetworkAnalyzer;

/// <summary>
/// Server-side localization (English by default, French on request). Every sentence the server builds (diagnosis, report,
/// errors, notes) goes through <see cref="T"/> with a key registered in both languages; nothing language-specific is ever
/// stored in session files (they hold codes, numbers and user input only). The language is per request (AsyncLocal), set from
/// the <c>lang</c> query parameter or the <c>X-Lang</c> header.
/// </summary>
public static partial class Loc
{
    public const string Default = "en";
    public static readonly string[] Languages = { "en", "fr" };

    static readonly AsyncLocal<string?> current = new();
    static readonly Dictionary<string, (string En, string Fr)> table = new();

    static Loc()
    {
        RegisterCore();
        RegisterDiagnosis();
        RegisterRouter();
        RegisterReport();
    }

    static readonly List<string> duplicates = new();

    /// <summary>Keys registered more than once (the first text is kept). Each is also written to stderr; a test requires the list to be empty.
    /// No exception here: thrown from the static constructor it would make the whole class unusable.</summary>
    public static IReadOnlyList<string> DuplicateKeys => duplicates;

    static void Add(string key, string en, string fr)
    {
        if (table.TryAdd(key, (en, fr))) return;
        duplicates.Add(key);
        Console.Error.WriteLine($"[loc] key registered twice: {key}");
    }

    public static string Normalize(string? lang) => lang != null && lang.StartsWith("fr", StringComparison.OrdinalIgnoreCase) ? "fr" : "en";

    public static string Lang
    {
        get => current.Value ?? Default;
        set => current.Value = Normalize(value);
    }

    /// <summary>Runs a block in a given language, then restores the previous one.</summary>
    public static IDisposable Scope(string lang) => new LangScope(lang);

    sealed class LangScope : IDisposable
    {
        readonly string? previous = current.Value;
        public LangScope(string lang) => current.Value = Normalize(lang);
        public void Dispose() => current.Value = previous;
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> missing = new();

    /// <summary>Keys that were asked for and are not registered (each is also written once to stderr).</summary>
    public static IReadOnlyCollection<string> MissingKeys => missing.Keys.ToList();

    // The application runs with InvariantGlobalization, so a "fr-FR" CultureInfo would still format with a dot: the French
    // separators are spelled out. Machine output (CSV, SVG coordinates, JSON) stays on the invariant culture.
    static readonly NumberFormatInfo FrNumbers = new() { NumberDecimalSeparator = ",", NumberGroupSeparator = " " };

    /// <summary>How numbers shown to the reader are written: decimal comma in French, dot in English.</summary>
    public static IFormatProvider Fmt => Lang == "fr" ? FrNumbers : CultureInfo.InvariantCulture;

    /// <summary>Translated text with {0}, {1}… placeholders filled (numbers in the reader's format). A missing key shows as ‹key›.</summary>
    public static string T(string key, params object?[] args)
    {
        if (!table.TryGetValue(key, out var v))
        {
            // a typo in a key or a forgotten translation: show it, and leave a trace once per key for the maintainers
            if (missing.TryAdd(key, 0)) Console.Error.WriteLine($"[i18n] missing translation key: {key}");
            return $"‹{key}›";
        }
        var tpl = Lang == "fr" ? v.Fr : v.En;
        return args.Length == 0 ? tpl : string.Format(Fmt, tpl, args);
    }

    public static string In(string lang, string key, params object?[] args)
    {
        using (Scope(lang)) return T(key, args);
    }

    public static IEnumerable<string> Keys => table.Keys;
    public static (string En, string Fr) Raw(string key) => table[key];

    /// <summary>The keys "prefix.1" … "prefix.count" (for lists such as the protocol steps). Only those: a step added to the table
    /// does not show up until the caller's <paramref name="count"/> is raised, and nothing signals the omission.</summary>
    public static List<string> List(string prefix, int count) => Enumerable.Range(1, count).Select(i => T($"{prefix}.{i}")).ToList();

    static void RegisterCore()
    {
        // ---- targets (labels are derived from id/role/host at display time, never stored)
        Add("target.gateway", "Gateway (router)", "Passerelle (routeur)");
        Add("target.gateway6", "Gateway (IPv6)", "Passerelle IPv6");
        Add("target.custom", "Custom ({0})", "Personnalisée ({0})");

        // ---- API errors
        Add("err.running", "A monitoring session is already running.", "Une surveillance est déjà en cours.");
        Add("err.stopping", "The previous session is still being closed: try again in a few seconds.", "La session précédente est en cours de fermeture : réessayez dans quelques secondes.");
        Add("err.invalid_duration", "Invalid duration.", "Durée invalide.");
        Add("err.invalid_link", "Invalid link type.", "Type de liaison invalide.");
        Add("err.shot_not_deleted", "The screenshot could not be deleted (file in use?): it is still on disk and still listed. Close what uses it and try again.", "La capture n'a pas pu être supprimée (fichier utilisé ?) : elle est toujours sur le disque et dans la liste. Fermez ce qui l'utilise et réessayez.");
        Add("err.internal","Internal error: the request failed. The details are in the application's error log.", "Erreur interne : la requête a échoué. Le détail figure dans le journal d'erreurs de l'application.");
        Add("err.invalid_number", "Invalid number.", "Nombre invalide.");
        Add("err.invalid_hotkey", "Invalid shortcut: '{0}'. Use at least one of Ctrl, Alt, Shift or Win plus one key (A-Z, 0-9, F1-F24), for example Ctrl+Alt+L.", "Raccourci invalide : '{0}'. Utilisez au moins une des touches Ctrl, Alt, Maj (Shift) ou Win avec une touche (A-Z, 0-9, F1-F24), par exemple Ctrl+Alt+L.");
        Add("err.invalid_host","Invalid address: '{0}'", "Adresse invalide : '{0}'");
        Add("err.invalid_port", "Invalid port: '{0}'", "Port invalide : '{0}'");
        Add("err.invalid_loadtest", "Invalid test parameter.", "Paramètre de test invalide.");
        Add("err.invalid_server_url", "Invalid test server address.", "Adresse de serveur de test invalide.");
        Add("err.confirm_required", "Confirmation required: this test deliberately saturates the connection.", "Confirmation requise : ce test sature volontairement la connexion.");
        Add("err.config_unreadable", "The settings file exists but cannot be read, so nothing was saved over it. Fix its permissions or move it away, then try again.", "Le fichier de réglages existe mais ne peut pas être lu : rien n'a été enregistré par-dessus. Corrigez ses droits ou déplacez-le, puis réessayez.");
        Add("err.test_running", "A test is already running.", "Un test est déjà en cours.");
        Add("err.session_too_short", "The running monitoring ends before the test is over ({0} s): restart it with more minutes.", "La surveillance en cours se termine avant la fin du test ({0} s) : relancez-la avec plus de minutes.");
        Add("err.invalid_profile", "A profile needs a name (30 characters at most, one per name), a duration of 1 to 180 minutes, a label of 80 characters at most and a valid destination. 20 profiles at most.", "Un profil demande un nom (30 caractères au plus, un par nom), une durée de 1 à 180 minutes, un libellé de 80 caractères au plus et une destination valide. 20 profils au plus.");
        Add("err.profile_not_found", "Profile not found.", "Profil introuvable.");
        Add("err.invalid_pair_code","The pairing code is 6 digits.", "Le code d'appairage comporte 6 chiffres.");
        Add("err.invalid_lan", "Port 1024-65535, duration 1-60 minutes, volume 50-5000 MB.", "Port 1024-65535, durée 1-60 minutes, volume 50-5000 Mo.");
        Add("err.lan_running", "The test server is already running.", "Le serveur de test est déjà démarré.");
        Add("err.lan_port", "Port {0} is already in use: choose another.", "Le port {0} est déjà utilisé : choisissez-en un autre.");
        Add("err.lan_confirm", "Confirmation required: this opens a port to the local network for a few minutes.", "Confirmation requise : cela ouvre un port sur le réseau local pendant quelques minutes.");
        Add("err.invalid_experiment","Give a name (60 characters at most), two different variant names (30 at most) and 2 to 5 repetitions.", "Indiquez un nom (60 caractères au plus), deux noms de variante différents (30 au plus) et 2 à 5 répétitions.");
        Add("err.too_many_experiments", "At most {0} experiments are kept: delete one first.", "{0} expériences au plus sont conservées : supprimez-en une d'abord.");
        Add("err.experiment_not_found", "Experiment not found.", "Expérience introuvable.");
        Add("err.experiment_complete", "Every step of this experiment has been started.", "Toutes les étapes de cette expérience ont été lancées.");
        Add("err.step_done", "This step is already recorded.", "Cette étape est déjà enregistrée.");
        Add("err.exp_link", "The active connection is \"{0}\" but this step needs \"{1}\". Switch connection (and wait a few seconds), then start again.", "La connexion active est « {0} » mais cette étape demande « {1} ». Changez de connexion (et patientez quelques secondes), puis relancez.");
        Add("err.invalid_ids","Give between 1 and 10 session numbers.", "Indiquez entre 1 et 10 numéros de session.");
        Add("err.session_not_found","Session not found.", "Session introuvable.");
        Add("err.not_found", "Not found.", "Introuvable.");
        Add("err.forbidden_host", "Host refused.", "Hôte refusé.");
        Add("err.content_type", "Content-Type: application/json required.", "Content-Type: application/json requis.");
        Add("err.too_large", "Request too large.", "Requête trop grande.");
        Add("err.invalid_json", "Invalid JSON.", "JSON invalide.");
        Add("err.object_expected", "JSON object expected.", "Objet JSON attendu.");
        Add("err.method", "Method not allowed.", "Méthode non autorisée.");
        Add("err.stop_first", "Stop the running monitoring first.", "Arrêtez d'abord la surveillance en cours.");
        Add("err.invalid_image", "Invalid image (PNG, JPEG or WebP).", "Image invalide (PNG, JPEG ou WebP).");
        Add("err.image_too_large", "Image too large (5 MB max).", "Image trop grande (5 Mo max).");
        Add("err.invalid_name", "Invalid name.", "Nom invalide.");
        Add("err.invalid_router", "Invalid router configuration.", "Configuration de routeur invalide.");
        Add("err.no_free_port", "No free port between {0} and {1}.", "Aucun port libre entre {0} et {1}.");
        Add("err.invalid_qos_value", "Invalid QoS type, unit or SQM answer.", "Type de QoS, unité ou réponse SQM invalide.");

        // ---- default labels
        Add("label.continuous", "Continuous monitoring", "Surveillance continue");
        Add("label.auto_mark","Auto (\"I'm lagging now\")", "Auto (« Je lag maintenant »)");
        Add("label.saturation_test", "Saturation test", "Test de saturation");

        // ---- recorder notes (stored as codes, translated when shown)
        Add("note.no_dns", "System DNS not detected: DNS measurements unavailable.", "DNS système non détecté : mesures DNS indisponibles.");
        Add("note.not_wifi", "Connection is not Wi-Fi (or unknown): no Wi-Fi measurements.", "Connexion non Wi-Fi (ou inconnue) : pas de mesures Wi-Fi.");
        Add("note.wifi_unavailable", "Wi-Fi details unavailable (Windows may require the location permission: Settings › Privacy › Location).", "Infos Wi-Fi indisponibles (Windows peut exiger l'autorisation de localisation : Paramètres › Confidentialité › Localisation).");
        Add("note.no_iface", "No readable physical network interface: computer traffic unavailable.", "Aucune interface réseau physique lisible : trafic de l'ordinateur indisponible.");
        Add("note.task_failed", "A measurement stopped unexpectedly during this session: some series may end before the others.", "Une mesure s'est arrêtée de façon inattendue pendant cette session : certaines séries peuvent s'arrêter avant les autres.");
        Add("note.write_failed", "Saving to disk failed (disk full or file locked): the measurements taken from now on are NOT being saved.", "L'écriture sur disque a échoué (disque plein ou fichier verrouillé) : les mesures prises à partir de maintenant ne sont PAS enregistrées.");
        Add("note.header_save_failed", "The end of the session could not be written to its header (disk full or file locked): its end time is missing, the measurements are kept.", "La fin de la session n'a pas pu être écrite dans son en-tête (disque plein ou fichier verrouillé) : l'heure de fin manque, les mesures sont conservées.");
        Add("session.recovered", "(header unreadable: session rebuilt from its measurements)", "(en-tête illisible : session reconstruite à partir de ses mesures)");
        Add("note.samples_dropped", "The disk could not keep up with the measurements: some were dropped, so this session has gaps.", "Le disque n'a pas suivi le rythme des mesures : certaines ont été abandonnées, cette session comporte donc des trous.");
        Add("note.counters_unreadable", "Network interface counters unreadable: computer traffic unavailable.", "Compteurs de l'interface réseau illisibles : trafic de l'ordinateur indisponible.");

        // ---- marks stored as codes
        Add("mark.gap", "System pause (sleep?) or freeze: no measurement over this interval (not counted as loss).", "Pause du système (veille ?) ou blocage : aucune mesure sur cet intervalle (pas compté comme perte).");
        Add("mark.roam", "Wi-Fi access point change (roaming): brief drop possible.", "Changement de point d'accès Wi-Fi (itinérance) : micro-coupure possible.");

        // ---- environment notes (derived from the stored adapters)
        Add("env.active_uncertain", "The system did not say which of these interfaces carries Internet traffic: {0} was taken first, check that it is the one you use.", "Le système n'indique pas laquelle de ces interfaces porte le trafic Internet : {0} est prise en premier, vérifiez que c'est bien celle que vous utilisez.");
        Add("env.multiple","Several interfaces have a gateway ({0}): the highest-priority one is measured ({1}).", "Plusieurs interfaces avec passerelle ({0}) : la plus prioritaire est mesurée ({1}).");
        Add("env.vpn", "VPN detected ({0}): Internet measurements may go through the tunnel; the measured gateway is the physical interface's.", "VPN détecté ({0}) : les mesures Internet passent peut-être par le tunnel ; la passerelle mesurée est celle de l'interface physique.");
        Add("env.noactive", "No active connection with a gateway detected.", "Aucune connexion active avec passerelle détectée.");
        Add("env.bridged", "\"{0}\" is a virtual interface (Hyper-V bridge / virtual machine): the physical link would be \"{1}\" ({2}), the link type is deduced from it.", "« {0} » est une interface virtuelle (pont Hyper-V / machine virtuelle) : la liaison physique serait « {1} » ({2}), le type de liaison en est déduit.");
        Add("kind.wifi", "Wi-Fi", "Wi-Fi");
        Add("kind.ethernet", "Ethernet", "Ethernet");

        // ---- traceroute
        Add("trace.error.unsupported", "Traceroute unavailable on this system (privileges required).", "Traceroute indisponible sur ce système (privilèges requis).");
        Add("trace.error.name_not_found", "Name not found.", "Nom introuvable.");
        Add("trace.error.cancelled", "Traceroute interrupted before it finished.", "Traceroute interrompu avant la fin.");
        Add("trace.error.failed", "Traceroute failed.", "Traceroute impossible.");
        Add("trace.nohops", "No readable hop.", "Aucun saut lisible.");
        Add("trace.intermediate", "Loss at hop(s) {0} but the following hops answer: compatible with the router rate-limiting or de-prioritising its own ICMP replies; this does not prove that no forwarded traffic is lost.", "Perte(s) au(x) saut(s) {0} mais les sauts suivants répondent : compatible avec un routeur qui limite ou dépriorise ses propres réponses ICMP ; cela ne prouve pas qu'aucun trafic acheminé n'est perdu.");
        Add("trace.step", "Latency goes from {0} to {1} ms at hop {2} and does not come back down to the destination. The increase is seen from this hop on; a traceroute alone cannot place its cause there, because return paths can differ and routers handle ICMP replies in their own way.", "La latence passe de {0} à {1} ms au saut {2} et ne redescend pas jusqu'à la destination. La hausse est observée à partir de ce saut ; un traceroute seul ne permet pas de localiser sa cause à cet endroit, car les chemins de retour peuvent différer et les routeurs traitent les réponses ICMP à leur façon.");
        Add("trace.unreached", "The destination did not answer the traceroute (may be ICMP filtering, not necessarily an outage).", "La destination n'a pas répondu au traceroute (peut être un filtrage ICMP, pas forcément une panne).");
        Add("trace.destloss", "{0}% loss at the destination (over {1} probes: too few to conclude alone).", "Perte de {0} % à la destination (sur {1} sondes : trop peu pour conclure seul).");

        // ---- load test phases
        Add("phase.idle", "Idle", "Repos");
        Add("phase.download", "Download", "Téléchargement");
        Add("phase.recovery1", "Recovery (after download)", "Récupération (après téléchargement)");
        Add("phase.upload", "Upload", "Envoi");
        Add("phase.recovery2", "Recovery (after upload)", "Récupération (après envoi)");
        Add("loadtest.link_note", "Indicative throughput: may be capped by the server, the Wi-Fi or the PC.", "Débit indicatif : peut être borné par le serveur, le Wi-Fi ou le PC.");

        // ---- definitions (shown in the UI, report and JSON export)
        Add("def.median", "Median: central value of the replies received.", "Médiane : valeur centrale des temps de réponse reçus.");
        Add("def.p95", "p95: at least 95% of the replies are at most this value (nearest rank).", "p95 : au moins 95 % des réponses sont au plus égales à cette valeur (rang le plus proche).");
        Add("def.loss", "Loss: requests without reply ÷ requests sent. System pauses (sleep) do not count.", "Perte : requêtes sans réponse ÷ requêtes envoyées. Les pauses système (veille) ne comptent pas.");
        Add("def.jitter", "Jitter: mean of |RTT(i) − RTT(i−1)| between two consecutive replies (a loss or a long pause breaks the chain).", "Gigue : moyenne de |RTT(i) − RTT(i−1)| entre deux réponses consécutives (une perte ou une longue pause interrompt la chaîne).");
    }
}
