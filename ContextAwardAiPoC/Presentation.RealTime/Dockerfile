FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff AS build
WORKDIR /build
COPY . .
RUN dotnet restore "Presentation.RealTime/Presentation.RealTime.csproj"
RUN dotnet build "Presentation.RealTime/Presentation.RealTime.csproj" -c Debug -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5 AS base
WORKDIR /app
COPY --from=build /app/publish .

# Run as the non-root user that the .NET base images define ($APP_UID).
USER $APP_UID

EXPOSE 443
ENTRYPOINT ["dotnet", "Presentation.RealTime.dll"]
