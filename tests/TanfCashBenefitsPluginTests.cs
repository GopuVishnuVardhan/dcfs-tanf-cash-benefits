using System;
using Microsoft.Xrm.Sdk;
using Moq;
using Xunit;
using DCFS.TanfCashBenefits;

namespace DCFS.TanfCashBenefits.Tests
{
    public class TanfCashBenefitsPluginTests
    {
        [Fact]
        public void Execute_ShouldCreateBenefitCase_WhenEligible()
        {
            var target = new Entity("dcfs_iestransaction", Guid.NewGuid());
            target["dcfs_transactiontype"] = new OptionSetValue(1); // TANF Cash
            target["dcfs_householdsize"] = 1;
            target["dcfs_grossincome"] = new Money(500m); // Eligible (< 50% FPL)

            var serviceMock = new Mock<IOrganizationService>();
            var contextMock = new Mock<IPluginExecutionContext>();
            contextMock.Setup(c => c.InputParameters).Returns(new ParameterCollection { { "Target", target } });

            var factoryMock = new Mock<IOrganizationServiceFactory>();
            factoryMock.Setup(f => f.CreateOrganizationService(It.IsAny<Guid?>())).Returns(serviceMock.Object);

            var tracingMock = new Mock<ITracingService>();
            var serviceProviderMock = new Mock<IServiceProvider>();
            serviceProviderMock.Setup(s => s.GetService(typeof(IPluginExecutionContext))).Returns(contextMock.Object);
            serviceProviderMock.Setup(s => s.GetService(typeof(IOrganizationServiceFactory))).Returns(factoryMock.Object);
            serviceProviderMock.Setup(s => s.GetService(typeof(ITracingService))).Returns(tracingMock.Object);

            var plugin = new TanfCashBenefitsPlugin();
            plugin.Execute(serviceProviderMock.Object);

            serviceMock.Verify(s => s.Create(It.Is<Entity>(e => e.LogicalName == "dcfs_benefitcase" && e.GetAttributeValue<Money>("dcfs_monthlybenefitamount").Value == 243m)), Times.Once);
        }
    }
}
