FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS build
WORKDIR /console-publishing
COPY . .

RUN dotnet publish \
           -c Debug \
           -o publish \
           /console-publishing/Presentation.Console/Presentation.Console.csproj

FROM mcr.microsoft.com/dotnet/runtime:10.0@sha256:116e9caba2b281671b9157a5ca8d1171ec0868b5cd00272500ab13a6dc384a48 AS runtime
WORKDIR /console-app
COPY --from=build /console-publishing/publish .

# Run as the non-root user that the .NET base images define ($APP_UID).
USER $APP_UID

ENTRYPOINT [ "dotnet", "Presentation.Console.dll" ]
