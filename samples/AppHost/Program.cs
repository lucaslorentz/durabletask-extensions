var builder = DistributedApplication.CreateBuilder(args);

var server = builder.AddDotnetProject("server", "../Server/Server.csproj");

builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithReference(server);

builder.AddDotnetProject("bpmnworker", "../BpmnWorker/BpmnWorker.csproj")
    .WithReference(server);

builder.AddDotnetProject("carworker", "../CarWorker/CarWorker.csproj")
    .WithReference(server);

builder.AddDotnetProject("flightworker", "../FlightWorker/FlightWorker.csproj")
    .WithReference(server);

builder.AddDotnetProject("hotelworker", "../HotelWorker/HotelWorker.csproj")
    .WithReference(server);

builder.AddDotnetProject("orchestrationworker", "../OrchestrationWorker/OrchestrationWorker.csproj")
    .WithReference(server);

builder.AddDotnetProject("ui", "../Ui/Ui.csproj")
    .WithReference(server);

builder.Build().Run();
