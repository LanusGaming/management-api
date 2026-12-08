FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first (cached as long as the project files don't change); the test project references the API
COPY Management.Api.csproj .
COPY tests/Management.Api.Tests/Management.Api.Tests.csproj tests/Management.Api.Tests/
RUN dotnet restore tests/Management.Api.Tests/Management.Api.Tests.csproj

COPY . .

# A failing test stops the build, so no image is pushed
RUN dotnet test tests/Management.Api.Tests/Management.Api.Tests.csproj -c Release --no-restore
RUN dotnet publish Management.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "Management.Api.dll"]
