namespace Eighty80.Application.Abstractions;

public interface IDecisionEngineResolver
{
    IDecisionEngine Resolve(string providerKey);
}
