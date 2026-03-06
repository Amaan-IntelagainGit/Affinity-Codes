//start latest code
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Linq;

namespace Custom.EventManagement.Plugins
{
    public class CreateEventRegistrationLeadPlugin : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            // Tracing service – used for Plugin Trace Log
            ITracingService tracing =
                (ITracingService)serviceProvider.GetService(typeof(ITracingService));

            // Plugin execution context
            IPluginExecutionContext context =
                (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));

            // Organization service
            IOrganizationServiceFactory factory =
                (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            IOrganizationService service =
                factory.CreateOrganizationService(context.UserId);

            tracing.Trace("CreateEventRegistrationLeadPlugin: Execution started.");

            try
            {
                // Validate Target
                if (!context.InputParameters.Contains("Target") ||
                    !(context.InputParameters["Target"] is Entity registration))
                {
                    tracing.Trace("Target entity missing or invalid.");
                    return;
                }

                // Ensure plugin runs only for Event Registration
                if (registration.LogicalName != "msevtmgt_eventregistration")
                {
                    tracing.Trace("Entity is not msevtmgt_eventregistration.");
                    return;
                }

                tracing.Trace("Processing Event Registration: {0}", registration.Id);

                // Retrieve Contact & Event references from registration
                EntityReference contactRef =
                    registration.GetAttributeValue<EntityReference>("msevtmgt_contactid");
                EntityReference eventRef =
                    registration.GetAttributeValue<EntityReference>("msevtmgt_eventid");

                if (contactRef == null || eventRef == null)
                    throw new InvalidPluginExecutionException(
                        "Contact or Event reference is missing on Event Registration.");

                tracing.Trace("ContactId: {0}, EventId: {1}", contactRef.Id, eventRef.Id);

                // Retrieve Contact record (source for most Lead fields)
                Entity contact = GetContact(service, contactRef.Id);
                if (contact == null)
                    throw new InvalidPluginExecutionException("Contact not found.");

                tracing.Trace("Contact retrieved successfully.");

                // Retrieve Event record
                Entity eventEntity = GetEvent(service, eventRef.Id);
                if (eventEntity == null)
                    throw new InvalidPluginExecutionException("Event not found.");

                tracing.Trace("Event retrieved successfully.");

                // Check if Lead creation is enabled on Event
                bool createLeads =
                    eventEntity.GetAttributeValue<bool>("msevtmgt_createleadsforeventregistrations");

                tracing.Trace("Create Leads Enabled: {0}", createLeads);

                if (!createLeads)
                {
                    tracing.Trace("Lead creation is disabled for this event.");
                    return;
                }

                // Prevent duplicate Lead creation
                if (LeadExists(service, contactRef.Id, eventRef.Id))
                {
                    tracing.Trace("Lead already exists for this Contact & Event.");
                    return;
                }

                // Create Lead
                Guid leadId = CreateLead(
                    service,
                    tracing,
                    contact,
                    registration,
                    eventEntity,
                    contactRef);

                tracing.Trace("Lead created successfully. LeadId: {0}", leadId);
            }
            catch (Exception ex)
            {
                tracing.Trace("Plugin error: {0}", ex.ToString());
                throw;
            }
        }

        // ===============================
        // Retrieve Contact
        // ===============================
        private Entity GetContact(IOrganizationService service, Guid contactId)
        {
            // 🔹 CHANGE #1: added ams_region
            QueryExpression query = new QueryExpression("contact")
            {
                ColumnSet = new ColumnSet(
                    "firstname",
                    "lastname",
                    "emailaddress1",
                    "parentcustomerid",
                    "address1_postalcode",
                    "adx_organizationname",
                    "ams_unitcount",
                    "ams_propertytype",
                    "ams_region" // ✅ added
                )
            };

            query.Criteria.AddCondition("contactid", ConditionOperator.Equal, contactId);
            return service.RetrieveMultiple(query).Entities.FirstOrDefault();
        }

        // ===============================
        // Retrieve Event
        // ===============================
        private Entity GetEvent(IOrganizationService service, Guid eventId)
        {
            QueryExpression query = new QueryExpression("msevtmgt_event")
            {
                ColumnSet = new ColumnSet(
                    "msevtmgt_name",
                    "msevtmgt_createleadsforeventregistrations"
                )
            };

            query.Criteria.AddCondition("msevtmgt_eventid", ConditionOperator.Equal, eventId);
            return service.RetrieveMultiple(query).Entities.FirstOrDefault();
        }

        // ===============================
        // Check Existing Lead
        // ===============================
        private bool LeadExists(
            IOrganizationService service,
            Guid contactId,
            Guid eventId)
        {
            QueryExpression query = new QueryExpression("lead")
            {
                ColumnSet = new ColumnSet(false),
                TopCount = 1
            };

            query.Criteria.AddCondition("parentcontactid", ConditionOperator.Equal, contactId);
            query.Criteria.AddCondition("msevtmgt_originatingeventid", ConditionOperator.Equal, eventId);

            return service.RetrieveMultiple(query).Entities.Any();
        }

        // ===============================
        // Create Lead
        // ===============================
        private Guid CreateLead(
            IOrganizationService service,
            ITracingService tracing,
            Entity contact,
            Entity registration,
            Entity eventEntity,
            EntityReference contactRef)
        {
            tracing.Trace("Creating Lead record.");

            Entity lead = new Entity("lead");

            // -------- Core Lead fields (from Contact & Event)
            lead["firstname"] = contact.GetAttributeValue<string>("firstname");
            lead["lastname"] = contact.GetAttributeValue<string>("lastname");
            lead["emailaddress1"] = contact.GetAttributeValue<string>("emailaddress1");
            lead["subject"] = eventEntity.GetAttributeValue<string>("msevtmgt_name");
            lead["parentcontactid"] = contactRef;
            lead["msevtmgt_originatingeventid"] =
                new EntityReference("msevtmgt_event", eventEntity.Id);

            tracing.Trace("Core Lead fields populated.");

            // -------- REQUIRED FIELD
            if (contact.Contains("ams_propertytype"))
            {
                lead["ams_propertytype"] = contact["ams_propertytype"];
                tracing.Trace("ams_propertytype set from Contact.");
            }
            else
            {
                throw new InvalidPluginExecutionException(
                    "Cannot create Lead: Property Type is missing on Contact.");
            }

            // -------- Company Name logic
            if (contact.Contains("parentcustomerid"))
            {
                EntityReference parent = contact.GetAttributeValue<EntityReference>("parentcustomerid");
                if (parent?.LogicalName == "account")
                {
                    Entity account = service.Retrieve(
                        "account",
                        parent.Id,
                        new ColumnSet("name"));

                    if (account.Contains("name"))
                    {
                        lead["companyname"] = account["name"];
                        tracing.Trace("Company Name set from Account.");
                    }
                }
            }

            if (!lead.Contains("companyname") &&
                contact.Contains("adx_organizationname"))
            {
                lead["companyname"] = contact["adx_organizationname"];
                tracing.Trace("Company Name set from adx_organizationname.");
            }

            // -------- Optional fields from Event Registration
            CopyIfExists(registration, lead, "ams_region");

            // 🔹 CHANGE #2: override ams_region from Contact
            if (contact.Contains("ams_region"))
            {
                lead["ams_region"] = contact["ams_region"];
                tracing.Trace("ams_region overridden from Contact.");
            }

            CopyIfExists(registration, lead, "ams_title");
            CopyIfExists(registration, lead, "ams_numberofboardmembers");
            CopyIfExists(registration, lead, "ams_contacttype");

            tracing.Trace("Optional fields copied from Event Registration.");

            // -------- Fields from Contact
            if (contact.Contains("address1_postalcode"))
                lead["address1_postalcode"] = contact["address1_postalcode"];

            if (contact.Contains("ams_unitcount"))
                lead["ams_unitcount"] = contact["ams_unitcount"];

            tracing.Trace("Contact-based fields set.");

            // -------- Static Lead Source
            lead["leadsourcecode"] = new OptionSetValue(1);
            lead["ams_leadsourcename"] = "Event Registration";

            tracing.Trace("Lead Source fields set.");

            return service.Create(lead);
        }

        // ===============================
        // Helper: Copy attribute safely
        // ===============================
        private void CopyIfExists(Entity source, Entity target, string attributeName)
        {
            if (source.Attributes.ContainsKey(attributeName))
                target[attributeName] = source[attributeName];
        }
    }
}
//End latest code



//end latest code





//start previous code


//using Microsoft.Xrm.Sdk;
//using Microsoft.Xrm.Sdk.Query;
//using System;
//using System.Linq;

//namespace Custom.EventManagement.Plugins
//{
//    public class CreateEventRegistrationLeadPlugin : IPlugin
//    {
//        public void Execute(IServiceProvider serviceProvider)
//        {
//            // Tracing service – used for Plugin Trace Log
//            ITracingService tracing =
//                (ITracingService)serviceProvider.GetService(typeof(ITracingService));

//            // Plugin execution context
//            IPluginExecutionContext context =
//                (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));

//            // Organization service
//            IOrganizationServiceFactory factory =
//                (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
//            IOrganizationService service =
//                factory.CreateOrganizationService(context.UserId);

//            tracing.Trace("CreateEventRegistrationLeadPlugin: Execution started.");

//            try
//            {
//                // Validate Target
//                if (!context.InputParameters.Contains("Target") ||
//                    !(context.InputParameters["Target"] is Entity registration))
//                {
//                    tracing.Trace("Target entity missing or invalid.");
//                    return;
//                }

//                // Ensure plugin runs only for Event Registration
//                if (registration.LogicalName != "msevtmgt_eventregistration")
//                {
//                    tracing.Trace("Entity is not msevtmgt_eventregistration.");
//                    return;
//                }

//                tracing.Trace("Processing Event Registration: {0}", registration.Id);

//                // Retrieve Contact & Event references from registration
//                EntityReference contactRef =
//                    registration.GetAttributeValue<EntityReference>("msevtmgt_contactid");
//                EntityReference eventRef =
//                    registration.GetAttributeValue<EntityReference>("msevtmgt_eventid");

//                if (contactRef == null || eventRef == null)
//                    throw new InvalidPluginExecutionException(
//                        "Contact or Event reference is missing on Event Registration.");

//                tracing.Trace("ContactId: {0}, EventId: {1}", contactRef.Id, eventRef.Id);

//                // Retrieve Contact record (source for most Lead fields)
//                Entity contact = GetContact(service, contactRef.Id);
//                if (contact == null)
//                    throw new InvalidPluginExecutionException("Contact not found.");

//                tracing.Trace("Contact retrieved successfully.");

//                // Retrieve Event record
//                Entity eventEntity = GetEvent(service, eventRef.Id);
//                if (eventEntity == null)
//                    throw new InvalidPluginExecutionException("Event not found.");

//                tracing.Trace("Event retrieved successfully.");

//                // Check if Lead creation is enabled on Event
//                bool createLeads =
//                    eventEntity.GetAttributeValue<bool>("msevtmgt_createleadsforeventregistrations");

//                tracing.Trace("Create Leads Enabled: {0}", createLeads);

//                if (!createLeads)
//                {
//                    tracing.Trace("Lead creation is disabled for this event.");
//                    return;
//                }

//                // Prevent duplicate Lead creation
//                if (LeadExists(service, contactRef.Id, eventRef.Id))
//                {
//                    tracing.Trace("Lead already exists for this Contact & Event.");
//                    return;
//                }

//                // Create Lead
//                Guid leadId = CreateLead(
//                    service,
//                    tracing,
//                    contact,
//                    registration,
//                    eventEntity,
//                    contactRef);

//                tracing.Trace("Lead created successfully. LeadId: {0}", leadId);
//            }
//            catch (Exception ex)
//            {
//                tracing.Trace("Plugin error: {0}", ex.ToString());
//                throw;
//            }
//        }

//        // ===============================
//        // Retrieve Contact
//        // ===============================
//        private Entity GetContact(IOrganizationService service, Guid contactId)
//        {
//            // Retrieve Contact fields used to populate Lead
//            QueryExpression query = new QueryExpression("contact")
//            {
//                ColumnSet = new ColumnSet(
//                    "firstname",
//                    "lastname",
//                    "emailaddress1",
//                    "parentcustomerid",
//                    "address1_postalcode",
//                    "adx_organizationname",
//                    "ams_unitcount",
//                    "ams_propertytype" // Required field for Lead
//                )
//            };

//            query.Criteria.AddCondition("contactid", ConditionOperator.Equal, contactId);
//            return service.RetrieveMultiple(query).Entities.FirstOrDefault();
//        }

//        // ===============================
//        // Retrieve Event
//        // ===============================
//        private Entity GetEvent(IOrganizationService service, Guid eventId)
//        {
//            // Retrieve Event settings related to Lead creation
//            QueryExpression query = new QueryExpression("msevtmgt_event")
//            {
//                ColumnSet = new ColumnSet(
//                    "msevtmgt_name",
//                    "msevtmgt_createleadsforeventregistrations"
//                )
//            };

//            query.Criteria.AddCondition("msevtmgt_eventid", ConditionOperator.Equal, eventId);
//            return service.RetrieveMultiple(query).Entities.FirstOrDefault();
//        }

//        // ===============================
//        // Check Existing Lead
//        // ===============================
//        private bool LeadExists(
//            IOrganizationService service,
//            Guid contactId,
//            Guid eventId)
//        {
//            // Prevent duplicate Lead creation
//            QueryExpression query = new QueryExpression("lead")
//            {
//                ColumnSet = new ColumnSet(false),
//                TopCount = 1
//            };

//            query.Criteria.AddCondition("parentcontactid", ConditionOperator.Equal, contactId);
//            query.Criteria.AddCondition("msevtmgt_originatingeventid", ConditionOperator.Equal, eventId);

//            return service.RetrieveMultiple(query).Entities.Any();
//        }

//        // ===============================
//        // Create Lead
//        // ===============================
//        private Guid CreateLead(
//            IOrganizationService service,
//            ITracingService tracing,
//            Entity contact,
//            Entity registration,
//            Entity eventEntity,
//            EntityReference contactRef)
//        {
//            tracing.Trace("Creating Lead record.");

//            Entity lead = new Entity("lead");

//            // -------- Core Lead fields (from Contact & Event)
//            lead["firstname"] = contact.GetAttributeValue<string>("firstname");
//            lead["lastname"] = contact.GetAttributeValue<string>("lastname");
//            lead["emailaddress1"] = contact.GetAttributeValue<string>("emailaddress1");
//            lead["subject"] = eventEntity.GetAttributeValue<string>("msevtmgt_name");
//            lead["parentcontactid"] = contactRef;
//            lead["msevtmgt_originatingeventid"] =
//                new EntityReference("msevtmgt_event", eventEntity.Id);

//            tracing.Trace("Core Lead fields populated.");

//            // -------- REQUIRED FIELD
//            // ams_propertytype is Business Required on Lead
//            // Retrieved from Contact
//            if (contact.Contains("ams_propertytype"))
//            {
//                lead["ams_propertytype"] = contact["ams_propertytype"];
//                tracing.Trace("ams_propertytype set from Contact.");
//            }
//            else
//            {
//                throw new InvalidPluginExecutionException(
//                    "Cannot create Lead: Property Type is missing on Contact.");
//            }

//            // -------- Company Name logic
//            // 1. From parent Account
//            if (contact.Contains("parentcustomerid"))
//            {
//                EntityReference parent = contact.GetAttributeValue<EntityReference>("parentcustomerid");
//                if (parent?.LogicalName == "account")
//                {
//                    Entity account = service.Retrieve(
//                        "account",
//                        parent.Id,
//                        new ColumnSet("name"));

//                    if (account.Contains("name"))
//                    {
//                        lead["companyname"] = account["name"];
//                        tracing.Trace("Company Name set from Account.");
//                    }
//                }
//            }

//            // 2. Fallback to adx_organizationname
//            if (!lead.Contains("companyname") &&
//                contact.Contains("adx_organizationname"))
//            {
//                lead["companyname"] = contact["adx_organizationname"];
//                tracing.Trace("Company Name set from adx_organizationname.");
//            }

//            // -------- Optional fields from Event Registration
//            CopyIfExists(registration, lead, "ams_region");
//            CopyIfExists(registration, lead, "ams_title");
//            CopyIfExists(registration, lead, "ams_numberofboardmembers");
//            CopyIfExists(registration, lead, "ams_contacttype");

//            tracing.Trace("Optional fields copied from Event Registration.");

//            // -------- Fields from Contact
//            if (contact.Contains("address1_postalcode"))
//                lead["address1_postalcode"] = contact["address1_postalcode"];

//            if (contact.Contains("ams_unitcount"))
//                lead["ams_unitcount"] = contact["ams_unitcount"];

//            tracing.Trace("Contact-based fields set.");

//            // -------- Static Lead Source
//            lead["leadsourcecode"] = new OptionSetValue(1);
//            lead["ams_leadsourcename"] = "Event Registration";

//            tracing.Trace("Lead Source fields set.");

//            // Create Lead record
//            return service.Create(lead);
//        }

//        // ===============================
//        // Helper: Copy attribute safely
//        // ===============================
//        private void CopyIfExists(Entity source, Entity target, string attributeName)
//        {
//            // Copies field only if present on source
//            if (source.Attributes.ContainsKey(attributeName))
//                target[attributeName] = source[attributeName];
//        }
//    }
//}

//End previous code


