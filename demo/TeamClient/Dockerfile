FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props .
COPY contracts/ contracts/
COPY demo/TeamClient/ demo/TeamClient/
RUN dotnet publish demo/TeamClient -c Release -o /publish -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /publish .
USER $APP_UID
ENTRYPOINT ["dotnet", "TeamClient.dll"]
