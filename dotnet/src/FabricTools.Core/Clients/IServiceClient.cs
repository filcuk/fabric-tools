namespace FabricTools.Clients;

/// <summary>A Fabric or Power BI client the sync orchestrator can authenticate up front and dispose.</summary>
public interface IServiceClient : IDisposable
{
    /// <summary>Acquire a token now so the first API call is not the first auth wait.</summary>
    void EnsureAuthenticated();
}
