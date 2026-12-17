var builder = DistributedApplication.CreateBuilder(args);

var server = builder.AddDotnetProject("server", "../samples/Server/Server.csproj");

builder.AddDotnetProject("api", "../samples/Api/Api.csproj")
    .WithReference(server);

builder.AddDotnetProject("bpmnworker", "../samples/BpmnWorker/BpmnWorker.csproj")
    .WithReference(server);

builder.AddDotnetProject("carworker", "../samples/CarWorker/CarWorker.csproj")
    .WithReference(server);

builder.AddDotnetProject("flightworker", "../samples/FlightWorker/FlightWorker.csproj")
    .WithReference(server);

builder.AddDotnetProject("hotelworker", "../samples/HotelWorker/HotelWorker.csproj")
    .WithReference(server);

builder.AddDotnetProject("orchestrationworker", "../samples/OrchestrationWorker/OrchestrationWorker.csproj")
    .WithReference(server);

builder.AddDotnetProject("ui", "../samples/Ui/Ui.csproj")
    .WithReference(server);

builder.Build().Run();
