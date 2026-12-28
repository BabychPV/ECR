# one of the two apps: api-up.sh old|new port
export MSYS_NO_PATHCONV=1; W=$1; P=$2; D=EcrMeas${W^}
cd D:/ecr-measure/$W/src/Ecr.Api
export ECR_ConnectionStrings__Ecr="Server=localhost;Database=$D;Trusted_Connection=True;TrustServerCertificate=True;Application Name=ecr-meas-$W" ECR_Auth__DataProtection__AllowUnprotectedKeys=true ECR_Jobs__Queue__Mode=Quartz ASPNETCORE_URLS=http://localhost:$P DOTNET_CLI_UI_LANGUAGE=en
exec timeout 7200 dotnet bin/Debug/net10.0/Ecr.Api.dll
