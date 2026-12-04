# The image of a node of the single-node runs: the measurement program, published by the driver for the
# runtime identifier of the manifest (Node/Driver/NodeDriver.cs), on the .NET runtime image already
# present on the machine. The driver passes the base as BASE from the manifest (Image.Base), builds with
# the published folder as its context and never pulls the base.
ARG BASE
FROM ${BASE}
WORKDIR /node
COPY . .
ENTRYPOINT ["dotnet", "Moltaro.Lattice.Measurements.dll"]
