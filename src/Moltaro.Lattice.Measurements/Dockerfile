# The image of a node of the single-node runs: the measurement program, published for linux-x64 by the
# driver (Node/NodeDriver.cs), on the .NET runtime image already present on the machine. The driver
# builds it with the published folder as its context and never pulls the base.
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /node
COPY . .
ENTRYPOINT ["dotnet", "Moltaro.Lattice.Measurements.dll"]
