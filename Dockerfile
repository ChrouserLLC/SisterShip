# Render build for SisterShip.
#
# Render's native language detection kept resolving this repository to Python
# and provisioning a Python 3.14 + Poetry environment, which then failed with
# "dotnet: command not found". A Dockerfile sidesteps language detection
# completely: Render builds whatever this file describes.
#
# Two-stage build - SDK to compile, ASP.NET runtime to run.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy the project files first so the restore layer caches independently of
# source edits.
COPY src/SisterShip.Shared/SisterShip.Shared.csproj      src/SisterShip.Shared/
COPY src/SisterShip.Client/SisterShip.Client.csproj      src/SisterShip.Client/
COPY src/SisterShip.Server/SisterShip.Server.csproj      src/SisterShip.Server/
RUN dotnet restore src/SisterShip.Server/SisterShip.Server.csproj

COPY . .
RUN dotnet publish src/SisterShip.Server/SisterShip.Server.csproj \
        -c Release \
        --no-restore \
        -o /app/publish


FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

# Render injects PORT and routes to it. Program.cs binds Kestrel with
# ListenAnyIP, so 0.0.0.0 is required - ListenLocalhost would start the
# process but Render could never reach it.
ENV PORT=8080
ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080

ENTRYPOINT ["dotnet", "SisterShip.Server.dll"]
