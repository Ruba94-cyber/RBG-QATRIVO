using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TestLoom.App.ViewModels;

/// <summary>Guida alle decisioni nella scheda Conflitti e apertura diretta della scheda giusta da notifiche e avvisi.</summary>
public partial class ImpostazioniViewModel
{
    internal const int SchedaConflitti = 3;
    internal const int SchedaInfo = 5;

    /// <summary>Scheda aperta in Impostazioni → Generale (stesso ordine delle TabItem della vista).</summary>
    [ObservableProperty] private int schedaGenerale;

    public void VaiAConflitti() { VaiAGenerale(); SchedaGenerale = SchedaConflitti; }
    public void VaiAFileConProblemi() { VaiAGenerale(); SchedaGenerale = SchedaInfo; }

    private int? _decisioniInSospeso;
    public int NumeroDecisioniInSospeso => _decisioniInSospeso ??=
        RecordForks.Count + ForkJournal.Count + TestConRevisioniConcorrenti.Count + ConflittiCopie.Count + ConflittiMaster.Count;
    public bool HaDecisioniInSospeso => NumeroDecisioniInSospeso > 0;

    internal enum StatoVerificaConflitti { InCorso, Completata, Fallita }
    private StatoVerificaConflitti _verificaCopie, _verificaMaster;
    private StatoVerificaConflitti VerificaCopie { set { _verificaCopie = value; NotificaGuidaConflitti(); } }
    private StatoVerificaConflitti VerificaMaster { set { _verificaMaster = value; NotificaGuidaConflitti(); } }
    /// <summary>Copie e cataloghi si leggono in background: "nessuna decisione" si puo' dire solo a lettura riuscita.</summary>
    private bool VerificaFallita => _verificaCopie == StatoVerificaConflitti.Fallita || _verificaMaster == StatoVerificaConflitti.Fallita;
    private bool VerificaInCorso => _verificaCopie == StatoVerificaConflitti.InCorso || _verificaMaster == StatoVerificaConflitti.InCorso;

    public string GuidaConflittiTitolo => NumeroDecisioniInSospeso switch
    {
        0 when VerificaFallita => Tx("Controllo dei conflitti non riuscito", "Conflict check failed", "Échec du contrôle des conflits"),
        0 when VerificaInCorso => Tx("Controllo dei conflitti in corso…", "Checking for conflicts…", "Contrôle des conflits en cours…"),
        0 => Tx("Nessuna decisione da prendere", "No decisions to make", "Aucune décision à prendre"),
        1 => Tx("1 decisione da prendere", "1 decision to make", "1 décision à prendre"),
        var n => string.Format(Tx("{0} decisioni da prendere", "{0} decisions to make", "{0} décisions à prendre"), n)
    };

    public string GuidaConflittiIntro => !HaDecisioniInSospeso && VerificaFallita
        ? Tx("Non è stato possibile leggere tutti gli elenchi, quindi potrebbero esserci decisioni che qui non vedi. Controlla che la cartella dati sia raggiungibile e premi Aggiorna nei riquadri sotto.",
             "Not all lists could be read, so there may be decisions you do not see here. Check that the data folder is reachable and press Refresh in the boxes below.",
             "Toutes les listes n'ont pas pu être lues : des décisions peuvent manquer ici. Vérifiez que le dossier de données est accessible et cliquez sur Actualiser dans les encadrés ci-dessous.")
        : !HaDecisioniInSospeso && VerificaInCorso
        ? Tx("Attendi qualche secondo.", "Wait a few seconds.", "Patientez quelques secondes.")
        : !HaDecisioniInSospeso
        ? Tx("Qui compaiono i dati salvati da due PC quasi nello stesso momento. Ora è tutto a posto: non devi fare nulla.",
             "Data saved by two PCs at almost the same time appears here. Everything is fine now: you do not need to do anything.",
             "Les données enregistrées par deux PC presque en même temps apparaissent ici. Tout est en ordre : vous n'avez rien à faire.")
        : _state.EMaster
            ? Tx("Due PC hanno salvato gli stessi dati quasi nello stesso momento e TestLoom non può sapere quale versione è giusta. Finché non decidi, nessuna versione viene cancellata.",
                 "Two PCs saved the same data at almost the same time and TestLoom cannot know which version is right. Until you decide, no version is deleted.",
                 "Deux PC ont enregistré les mêmes données presque en même temps et TestLoom ne peut pas savoir quelle version est la bonne. Tant que vous ne décidez pas, aucune version n'est supprimée.")
            : Tx("Due PC hanno salvato gli stessi dati quasi nello stesso momento. Tu non devi fare nulla qui: avvisa un Master, che sceglierà la versione giusta. Nessuna versione viene cancellata nel frattempo.",
                 "Two PCs saved the same data at almost the same time. You do not need to do anything here: tell a Master, who will choose the right version. No version is deleted in the meantime.",
                 "Deux PC ont enregistré les mêmes données presque en même temps. Vous n'avez rien à faire ici : prévenez un Master, qui choisira la bonne version. Aucune version n'est supprimée entre-temps.");

    public bool MostraPassiGuidaConflitti => HaDecisioniInSospeso && _state.EMaster;
    public string GuidaConflittiPasso1 => Tx(
        "1. Premi «Confronta e risolvi»: vedi le due versioni affiancate e scegli campo per campo. È la strada consigliata.",
        "1. Press \"Compare and resolve\": you see the two versions side by side and choose field by field. This is the recommended way.",
        "1. Cliquez sur « Comparer et résoudre » : les deux versions s'affichent côte à côte et vous choisissez champ par champ. C'est la voie conseillée.");
    public string GuidaConflittiPasso2 => Tx(
        "2. Usa «Mantieni versione corrente» o «Usa questa versione» solo se una versione è tutta giusta: ciò che c'è di diverso nelle altre si perde. Prima di confermare vedi l'elenco.",
        "2. Use \"Keep current version\" or \"Use this version\" only if one version is entirely right: whatever differs in the others is lost. You see the list before confirming.",
        "2. Utilisez « Garder la version actuelle » ou « Utiliser cette version » seulement si une version est entièrement correcte : ce qui diffère dans les autres est perdu. La liste s'affiche avant la confirmation.");
    public string GuidaConflittiPasso3 => Tx(
        "3. Non sei sicuro? Aspetta e chiedi a chi ha fatto le modifiche: nome e data sono indicati quando sono noti. Aspettare non fa perdere dati; intanto alcune voci restano bloccate.",
        "3. Not sure? Wait and ask whoever made the changes: name and date are shown when known. Waiting loses no data; meanwhile some entries stay locked.",
        "3. Pas sûr ? Attendez et demandez à l'auteur des modifications : nom et date sont indiqués s'ils sont connus. Attendre ne fait perdre aucune donnée ; certaines entrées restent verrouillées entre-temps.");

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not (nameof(RecordForks) or nameof(ForkJournal) or nameof(TestConRevisioniConcorrenti)
            or nameof(ConflittiCopie) or nameof(ConflittiMaster))) return;
        _decisioniInSospeso = null;
        NotificaGuidaConflitti();
    }

    private void NotificaGuidaConflitti()
    {
        OnPropertyChanged(nameof(NumeroDecisioniInSospeso));
        OnPropertyChanged(nameof(HaDecisioniInSospeso));
        OnPropertyChanged(nameof(MostraPassiGuidaConflitti));
        OnPropertyChanged(nameof(GuidaConflittiTitolo));
        OnPropertyChanged(nameof(GuidaConflittiIntro));
    }

    public string FileConProblemiGuida => Tx(
        "TestLoom non riesce a leggere questi file e li ha messi da parte: gli altri dati funzionano. Finché non sono sistemati, ciò che contengono non compare in elenchi e report. Nessun file è stato cancellato.\n\n" +
        "Cosa fare, in quest'ordine:\n" +
        "1. Aspetta qualche minuto e premi Aggiorna nella barra laterale: spesso OneDrive sta ancora scaricando il file.\n" +
        "2. Se resta qui, recupera una versione precedente: tasto destro sul file in OneDrive → Cronologia versioni. È la via più sicura.\n" +
        "3. Solo se non c'è una versione precedente, usa «Prova a riparare»: corregge la struttura del file, ma se il file è stato tagliato a metà la parte mancante non torna. Prima viene salvata una copia dell'originale.",
        "TestLoom cannot read these files and has set them aside: the other data works. Until they are fixed, their content does not appear in lists and reports. No file has been deleted.\n\n" +
        "What to do, in this order:\n" +
        "1. Wait a few minutes and press Refresh in the sidebar: OneDrive is often still downloading the file.\n" +
        "2. If it stays here, recover an earlier version: right-click the file in OneDrive → Version history. This is the safest way.\n" +
        "3. Only if there is no earlier version, use \"Try to repair\": it fixes the file structure, but if the file was cut in half the missing part does not come back. A copy of the original is saved first.",
        "TestLoom ne peut pas lire ces fichiers et les a mis de côté : les autres données fonctionnent. Tant qu'ils ne sont pas corrigés, leur contenu n'apparaît pas dans les listes et rapports. Aucun fichier n'a été supprimé.\n\n" +
        "Que faire, dans cet ordre :\n" +
        "1. Attendez quelques minutes et cliquez sur Actualiser dans la barre latérale : souvent OneDrive télécharge encore le fichier.\n" +
        "2. S'il reste ici, récupérez une version antérieure : clic droit sur le fichier dans OneDrive → Historique des versions. C'est la voie la plus sûre.\n" +
        "3. Seulement s'il n'y a pas de version antérieure, utilisez « Essayer de réparer » : la structure est corrigée, mais si le fichier a été coupé, la partie manquante ne revient pas. Une copie de l'original est d'abord enregistrée.");
    public string ApriFileConProblemiTip => Tx(
        "Apre il file tecnico così com'è. Serve a chi conosce il formato: modificarlo a mano può peggiorare il problema.",
        "Opens the technical file as it is. For people who know the format: editing it by hand can make the problem worse.",
        "Ouvre le fichier technique tel quel. Réservé à ceux qui connaissent le format : le modifier à la main peut aggraver le problème.");
}
