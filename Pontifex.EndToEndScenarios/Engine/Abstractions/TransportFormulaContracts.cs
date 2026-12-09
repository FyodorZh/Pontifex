using System;

namespace Pontifex.EndToEndScenarios
{
    public delegate TransportFormulaResult TransportFormulaProvider();

    public readonly struct TransportFormulaPair
    {
        public TransportFormulaPair(string serverFormula, string clientFormula)
        {
            ServerFormula = serverFormula;
            ClientFormula = clientFormula;
        }

        public string ServerFormula { get; }

        public string ClientFormula { get; }
    }

    public readonly struct TransportFormulaResult
    {
        public TransportFormulaResult(TransportFormulaPair formulas, IAsyncDisposable? context)
        {
            Formulas = formulas;
            Context = context;
        }

        public TransportFormulaPair Formulas { get; }

        public IAsyncDisposable? Context { get; }
    }
}
