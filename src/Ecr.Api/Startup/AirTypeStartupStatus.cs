// src/Ecr.Api/Startup/AirTypeStartupStatus.cs
namespace Ecr.Api.Startup;

/// <summary>Whether <c>AirTypeStartupStep</c> has to be repeated, and when.</summary>
public sealed class AirTypeStartupStatus : StartupRetryStatus;
