using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>
/// Regola utente 2026-12: report, export, stato WU e copertura considerano SOLO l'ultima revisione di un Test; le
/// precedenti restano storico. Il conteggio per operatore conta invece +1 per ogni esecuzione riconosciuta (un esito
/// cambiato), e un'operazione vale 1 anche se coinvolge piu' componente.
/// </summary>
public sealed class SoloUltimaRevisioneTests
{
    private const string WuErrata = "TRUCK.SOSTECU_M_SRR2";
    private const string WuCorretta = "TRUCK.ECUREPROG_M_SRR2";

    [Fact]
    public void OperazioneSuPiuEcu_ValeUno()
    {
        var test = new TestCase { Id = "T-1", Componente = new EcuSelection(new[] { "BCM", "ECM" }) };
        test.Esecuzioni.Add(Revisione(1, "Anna", Operazione(Esito.Conforme, componente: new[] { "BCM", "ECM" })));

        Assert.Equal(1, OperationalSemantics.CountAttemptUnits(test));
        Assert.Equal(1, OperationalSemantics.CountEffectiveUnits(test));
        Assert.Equal(new[] { 1 }, OperationalSemantics.OperatorWorkUnitsPerRevision(test));
        Assert.Equal(1, Assert.Single(OperationalSemantics.EnumerateOperatorWork(test)).Units);
    }

    [Fact]
    public void Operatore_EsitoCambiatoInNuovaRevisione_ContaUnoInPiu()
    {
        var test = new TestCase { Id = "T-1", Componente = new EcuSelection(new[] { "BCM" }) };
        var uid = Guid.NewGuid();
        test.Esecuzioni.Add(Revisione(1, "Anna", Operazione(Esito.NonConforme, uid: uid)));
        test.Esecuzioni.Add(Revisione(2, "Bruno", Operazione(Esito.Conforme, uid: uid)));

        var lavoro = OperationalSemantics.EnumerateOperatorWork(test).Select(x => (x.Operatore, x.Units)).ToList();

        Assert.Equal(new[] { ("Anna", 1), ("Bruno", 1) }, lavoro);
    }

    private static TestCase TestCorretto()
    {
        var test = new TestCase { Id = "T-VV-0122", Componente = new EcuSelection(new[] { "SRR2" }) };
        var uid = Guid.NewGuid();
        test.Esecuzioni.Add(Revisione(1, "Anna", Operazione(Esito.Conforme, WuErrata, uid)));
        test.Esecuzioni.Add(Revisione(2, "Anna", Operazione(Esito.Conforme, WuCorretta, uid)));
        return test;
    }

    private static Esecuzione Revisione(int numero, string operatore, params Condizione[] condizioni) => new()
    {
        Iterazione = numero, Operatore = operatore, Data = new DateTime(2026, 12, numero),
        Esito = Esito.Conforme, Condizioni = condizioni.ToList(),
    };

    private static Condizione Operazione(Esito esito, string? wu = null, Guid? uid = null, string[]? componente = null)
    {
        var c = new Condizione { Esito = esito, Componente = new EcuSelection(componente ?? Array.Empty<string>()) };
        if (uid.HasValue) c.Uid = uid.Value;
        if (wu != null) c.ValoriStrumenti["UnitLogger::Pacchetto"] = wu;
        return c;
    }
}
