# Restoring the payment contracts package

The payment server references `PaymentModule.Contracts` in `src/PaymentModule.Application/PaymentModule.Application.csproj`. The SDK repository builds the package, and the server restores it from the public NuGet.org source in `NuGet.Config`.

Run `dotnet restore PaymentModule.Solution.sln` to download the referenced version. Standard `dotnet build`, `dotnet run`, and `dotnet publish` commands restore packages automatically. The publish output includes `PaymentModule.Contracts.dll` alongside the API, so deployment uses the DLL from that output.

For an intentional change to the request, response, or event format, publish the updated contracts from the SDK repository, bump the version in the server project, and run the server's contract and integration tests against the new package. Upgrade callers in the same release window for breaking changes unless the server supports both formats during the rollout.
