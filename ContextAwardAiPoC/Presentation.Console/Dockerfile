FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS build
WORKDIR /console-publishing
COPY . .

RUN dotnet publish \
           -c Debug \
           -o publish \
           /console-publishing/Presentation.Console/Presentation.Console.csproj

FROM mcr.microsoft.com/dotnet/runtime:10.0-alpine@sha256:7518aaad9e4328001518006a7e8b3fcf6ce8f8816355574f7264c1fa0a0ce188 AS runtime
WORKDIR /console-app
COPY --from=build /console-publishing/publish .

ENTRYPOINT [ "dotnet", "Presentation.Console.dll" ]
