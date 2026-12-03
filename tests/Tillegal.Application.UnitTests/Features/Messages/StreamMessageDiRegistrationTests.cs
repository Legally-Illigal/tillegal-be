using System.Collections.Generic;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Tillegal.Application;
using Tillegal.Application.Features.Messages.Commands.StreamMessage;
using Xunit;

namespace Tillegal.Application.UnitTests.Features.Messages;

public class StreamMessageDiRegistrationTests
{
    [Fact]
    public void StreamMessageHandler_ShouldBeRegisteredInMediatR()
    {
        var services = new ServiceCollection();
        services.AddApplication();

        var handlerServiceType = typeof(IRequestHandler<
            StreamMessageCommand,
            IAsyncEnumerable<StreamMessageEvent>>);

        var descriptor = Assert.Single(
            services.Where(d => d.ServiceType == handlerServiceType));

        Assert.Equal(typeof(StreamMessageCommandHandler), descriptor.ImplementationType);
    }
}
