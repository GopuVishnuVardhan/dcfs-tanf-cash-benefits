using System;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace DCFS.TanfCashBenefits
{
    /// <summary>
    /// DCFS TANF Cash Benefits Plugin.
    /// <para>
    /// Triggered when a new IES transaction of type "TANF Cash" is recorded in
    /// <c>dcfs_iestransaction</c>.  The plugin applies Illinois TANF eligibility
    /// rules (50% FPL income limit), calculates the household-size-based monthly
    /// benefit, and creates or updates the linked <c>dcfs_benefitcase</c> record
    /// with the eligibility determination, benefit amount, and renewal date.
    /// </para>
    /// <remarks>
    /// Registration:
    ///   Entity:  dcfs_iestransaction
    ///   Messages: Create
    ///   Stage:   Post-Operation (40)
    ///   Mode:    Synchronous (0)
    ///   No filtering attributes required (plugin inspects the transaction type itself)
    /// </remarks>
    /// </summary>
    public class TanfCashBenefitsPlugin : IPlugin
    {
        // -----------------------------------------------------------------------
        //  Nested constants class
        // -----------------------------------------------------------------------

        /// <summary>
        /// All program-level constants for the TANF Cash Benefits plugin.
        /// Monetary amounts are in USD.  FPL figures reflect 2024 DHHS guidelines.
        /// Illinois TANF benefit amounts reflect the FY2024 IDHS grant schedule.
        /// </summary>
        public static class TanfConstants
        {
            // ---- Entity names -----------------------------------------------
            /// <summary>IES transaction entity logical name.</summary>
            public const string IesTransactionEntity = "dcfs_iestransaction";

            /// <summary>Benefit case entity logical name.</summary>
            public const string BenefitCaseEntity = "dcfs_benefitcase";

            // ---- IES transaction fields ------------------------------------
            /// <summary>Option-set: type of IES transaction.</summary>
            public const string TransactionTypeField = "dcfs_transactiontype";

            /// <summary>Option-set value representing a TANF Cash transaction.</summary>
            public const int TransactionTypeTanfCash = 1;

            /// <summary>Lookup to the client (contact) on the transaction.</summary>
            public const string ClientIdField = "dcfs_clientid";

            /// <summary>Integer household size on the transaction.</summary>
            public const string HouseholdSizeField = "dcfs_householdsize";

            /// <summary>Monthly gross income (Money) on the transaction.</summary>
            public const string GrossIncomeField = "dcfs_grossincome";

            /// <summary>Date of the IES transaction.</summary>
            public const string TransactionDateField = "dcfs_transactiondate";

            // ---- Benefit case fields ----------------------------------------
            /// <summary>Benefit type text field on the benefit case.</summary>
            public const string BenefitTypeField = "dcfs_benefittype";

            /// <summary>Benefit type label written to the case.</summary>
            public const string BenefitTypeLabel = "TANF Cash";

            /// <summary>Lookup to the client on the benefit case.</summary>
            public const string BenefitCaseClientIdField = "dcfs_clientid";

            /// <summary>Monthly benefit amount (Money) on the benefit case.</summary>
            public const string MonthlyBenefitAmountField = "dcfs_monthlybenefitamount";

            /// <summary>Eligibility status text on the benefit case.</summary>
            public const string EligibilityStatusField = "dcfs_eligibilitystatus";

            /// <summary>Eligibility status value when the household qualifies.</summary>
            public const string EligibleStatus = "Eligible";

            /// <summary>Eligibility status value when the household does not qualify.</summary>
            public const string IneligibleStatus = "Ineligible";

            /// <summary>Date the eligibility determination was made.</summary>
            public const string DeterminationDateField = "dcfs_determinationdate";

            /// <summary>Date the case must be renewed (determination date + 6 months).</summary>
            public const string NextRenewalDateField = "dcfs_nextrenewaldate";

            /// <summary>Lookup back to the originating IES transaction.</summary>
            public const string IesTransactionIdField = "dcfs_iestransactionid";

            // ---- Federal Poverty Level 2024 (annual, USD) -------------------
            /// <summary>FPL for 1-person household (2024 DHHS).</summary>
            public const decimal Fpl1Person = 15_060m;

            /// <summary>FPL for 2-person household (2024 DHHS).</summary>
            public const decimal Fpl2Person = 20_440m;

            /// <summary>Additional FPL per person beyond 2 (2024 DHHS).</summary>
            public const decimal FplAdditionalPerPerson = 5_380m;

            /// <summary>Illinois TANF income limit as a fraction of FPL (50%).</summary>
            public const decimal TanfFplPercentage = 0.50m;

            // ---- Illinois TANF monthly benefit amounts (FY2024 IDHS) --------
            /// <summary>Monthly TANF grant for household size 1.</summary>
            public const decimal Benefit1Person = 243m;

            /// <summary>Monthly TANF grant for household size 2.</summary>
            public const decimal Benefit2Person = 342m;

            /// <summary>Monthly TANF grant for household size 3.</summary>
            public const decimal Benefit3Person = 432m;

            /// <summary>Monthly TANF grant for household size 4.</summary>
            public const decimal Benefit4Person = 518m;

            /// <summary>Base amount for household size 5+.</summary>
            public const decimal Benefit5PlusBase = 518m;

            /// <summary>Per-person increment above size 4 for the 5+ household tier.</summary>
            public const decimal Benefit5PlusIncrement = 50m;

            /// <summary>Renewal period in months from the determination date.</summary>
            public const int RenewalMonths = 6;
        }

        // -----------------------------------------------------------------------
        //  Nested eligibility calculator
        // -----------------------------------------------------------------------

        /// <summary>
        /// Encapsulates TANF eligibility and benefit-amount calculation logic,
        /// separated from the plugin entry point for unit-testability.
        /// </summary>
        public static class EligibilityCalculator
        {
            /// <summary>
            /// Calculates the annual Federal Poverty Level for the given household size.
            /// Formula: FPL_1person + (householdSize - 1) * additionalPerPerson
            /// (with special handling for 1-person and 2-person flat amounts).
            /// </summary>
            /// <param name="householdSize">Number of people in the household (minimum 1).</param>
            /// <returns>Annual FPL in USD.</returns>
            public static decimal CalculateAnnualFpl(int householdSize)
            {
                if (householdSize <= 1)
                    return TanfConstants.Fpl1Person;

                if (householdSize == 2)
                    return TanfConstants.Fpl2Person;

                // 3+ persons: $20,440 + (size - 2) * $5,380
                return TanfConstants.Fpl2Person +
                       ((householdSize - 2) * TanfConstants.FplAdditionalPerPerson);
            }

            /// <summary>
            /// Calculates the monthly Illinois TANF income limit (50% of annual FPL / 12).
            /// </summary>
            /// <param name="householdSize">Number of people in the household.</param>
            /// <returns>Monthly income limit in USD.</returns>
            public static decimal CalculateMonthlyIncomeLimit(int householdSize)
            {
                decimal annualFpl = CalculateAnnualFpl(householdSize);
                decimal annualLimit = annualFpl * TanfConstants.TanfFplPercentage;
                return Math.Round(annualLimit / 12m, 2);
            }

            /// <summary>
            /// Determines whether the household's gross monthly income falls
            /// at or below the Illinois TANF income limit.
            /// </summary>
            /// <param name="grossMonthlyIncome">Household gross monthly income (USD).</param>
            /// <param name="householdSize">Number of people in the household.</param>
            /// <returns><see langword="true"/> if the household is eligible for TANF.</returns>
            public static bool IsEligible(decimal grossMonthlyIncome, int householdSize)
            {
                decimal limit = CalculateMonthlyIncomeLimit(householdSize);
                return grossMonthlyIncome <= limit;
            }

            /// <summary>
            /// Returns the Illinois TANF monthly cash benefit for the given household size.
            /// </summary>
            /// <param name="householdSize">Number of people in the household (minimum 1).</param>
            /// <returns>Monthly benefit amount in USD.</returns>
            public static decimal CalculateMonthlyBenefit(int householdSize)
            {
                switch (householdSize)
                {
                    case 1:
                        return TanfConstants.Benefit1Person;

                    case 2:
                        return TanfConstants.Benefit2Person;

                    case 3:
                        return TanfConstants.Benefit3Person;

                    case 4:
                        return TanfConstants.Benefit4Person;

                    default: // 5+
                        return TanfConstants.Benefit5PlusBase +
                               (TanfConstants.Benefit5PlusIncrement * (householdSize - 4));
                }
            }
        }

        // -----------------------------------------------------------------------
        //  IPlugin.Execute entry point
        // -----------------------------------------------------------------------

        /// <summary>
        /// Entry point called by the Dataverse execution pipeline.
        /// </summary>
        /// <param name="serviceProvider">Sandbox-injected service provider.</param>
        /// <exception cref="InvalidPluginExecutionException">
        /// Raised on critical, non-recoverable processing errors.
        /// </exception>
        public void Execute(IServiceProvider serviceProvider)
        {
            // ------------------------------------------------------------------
            // 1. Resolve services
            // ------------------------------------------------------------------
            if (serviceProvider == null)
                throw new ArgumentNullException(nameof(serviceProvider));

            ITracingService tracingService =
                (ITracingService)serviceProvider.GetService(typeof(ITracingService));

            IPluginExecutionContext context =
                (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));

            IOrganizationServiceFactory serviceFactory =
                (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));

            IOrganizationService orgService =
                serviceFactory.CreateOrganizationService(context.UserId);

            tracingService.Trace(
                "[TanfCashBenefits] Plugin triggered. Message={0}, Stage={1}, Entity={2}",
                context.MessageName, context.Stage, context.PrimaryEntityName);

            // ------------------------------------------------------------------
            // 2. Guard: validate Target
            // ------------------------------------------------------------------
            if (!context.InputParameters.Contains("Target") ||
                !(context.InputParameters["Target"] is Entity))
            {
                tracingService.Trace("[TanfCashBenefits] Target missing or not an Entity. Exiting.");
                return;
            }

            Entity target = (Entity)context.InputParameters["Target"];

            if (!string.Equals(target.LogicalName, TanfConstants.IesTransactionEntity,
                    StringComparison.OrdinalIgnoreCase))
            {
                tracingService.Trace("[TanfCashBenefits] Wrong entity '{0}'. Exiting.", target.LogicalName);
                return;
            }

            // ------------------------------------------------------------------
            // 3. Check transaction type — exit unless it is TANF Cash (1)
            // ------------------------------------------------------------------
            OptionSetValue? transactionType =
                target.GetAttributeValue<OptionSetValue>(TanfConstants.TransactionTypeField);

            if (transactionType == null ||
                transactionType.Value != TanfConstants.TransactionTypeTanfCash)
            {
                tracingService.Trace(
                    "[TanfCashBenefits] Transaction type is '{0}' (not TANF Cash). Exiting gracefully.",
                    transactionType?.Value.ToString() ?? "null");
                return;
            }

            tracingService.Trace("[TanfCashBenefits] Transaction type is TANF Cash. Proceeding with eligibility determination.");

            // ------------------------------------------------------------------
            // 4. Read required fields
            // ------------------------------------------------------------------
            EntityReference? clientRef =
                target.GetAttributeValue<EntityReference>(TanfConstants.ClientIdField);

            int householdSize = target.GetAttributeValue<int>(TanfConstants.HouseholdSizeField);
            if (householdSize < 1) householdSize = 1; // safety floor

            Money? grossIncomeMoney =
                target.GetAttributeValue<Money>(TanfConstants.GrossIncomeField);
            decimal grossMonthlyIncome = grossIncomeMoney?.Value ?? 0m;

            DateTime transactionDate =
                target.GetAttributeValue<DateTime>(TanfConstants.TransactionDateField);
            if (transactionDate == DateTime.MinValue)
                transactionDate = DateTime.UtcNow;

            tracingService.Trace(
                "[TanfCashBenefits] HouseholdSize={0}, GrossMonthlyIncome={1:C}, TransactionDate={2:d}",
                householdSize, grossMonthlyIncome, transactionDate);

            // ------------------------------------------------------------------
            // 5. Apply eligibility rules
            // ------------------------------------------------------------------
            decimal monthlyIncomeLimit = EligibilityCalculator.CalculateMonthlyIncomeLimit(householdSize);
            bool isEligible = EligibilityCalculator.IsEligible(grossMonthlyIncome, householdSize);

            tracingService.Trace(
                "[TanfCashBenefits] MonthlyIncomeLimit={0:C}, Eligible={1}",
                monthlyIncomeLimit, isEligible);

            // ------------------------------------------------------------------
            // 6. Calculate benefit amount
            // ------------------------------------------------------------------
            decimal monthlyBenefitAmount = 0m;

            if (isEligible)
            {
                monthlyBenefitAmount = EligibilityCalculator.CalculateMonthlyBenefit(householdSize);
                tracingService.Trace("[TanfCashBenefits] Monthly benefit calculated: {0:C}", monthlyBenefitAmount);
            }
            else
            {
                tracingService.Trace("[TanfCashBenefits] Household is ineligible. Monthly benefit = $0.");
            }

            // ------------------------------------------------------------------
            // 7. Create the dcfs_benefitcase record
            // ------------------------------------------------------------------
            DateTime determinationDate = DateTime.UtcNow.Date;
            DateTime nextRenewalDate   = determinationDate.AddMonths(TanfConstants.RenewalMonths);

            Entity benefitCase = new Entity(TanfConstants.BenefitCaseEntity);
            benefitCase[TanfConstants.BenefitTypeField]          = TanfConstants.BenefitTypeLabel;
            benefitCase[TanfConstants.BenefitCaseClientIdField]  = clientRef;
            benefitCase[TanfConstants.MonthlyBenefitAmountField] = new Money(monthlyBenefitAmount);
            benefitCase[TanfConstants.EligibilityStatusField]    = isEligible
                ? TanfConstants.EligibleStatus
                : TanfConstants.IneligibleStatus;
            benefitCase[TanfConstants.DeterminationDateField]    = determinationDate;
            benefitCase[TanfConstants.NextRenewalDateField]      = nextRenewalDate;
            benefitCase[TanfConstants.IesTransactionIdField]     =
                new EntityReference(TanfConstants.IesTransactionEntity, target.Id);

            tracingService.Trace(
                "[TanfCashBenefits] Creating dcfs_benefitcase: Status={0}, Monthly={1:C}, " +
                "DeterminationDate={2:d}, NextRenewalDate={3:d}",
                isEligible ? TanfConstants.EligibleStatus : TanfConstants.IneligibleStatus,
                monthlyBenefitAmount, determinationDate, nextRenewalDate);

            try
            {
                Guid benefitCaseId = orgService.Create(benefitCase);
                tracingService.Trace(
                    "[TanfCashBenefits] dcfs_benefitcase created successfully. Id={0}", benefitCaseId);
            }
            catch (Exception ex) when (!(ex is InvalidPluginExecutionException))
            {
                string errorMsg =
                    $"[TanfCashBenefits] Failed to create dcfs_benefitcase record: {ex.Message}";
                tracingService.Trace(errorMsg);
                throw new InvalidPluginExecutionException(errorMsg, ex);
            }

            tracingService.Trace("[TanfCashBenefits] Plugin completed successfully.");
        }
    }
}
