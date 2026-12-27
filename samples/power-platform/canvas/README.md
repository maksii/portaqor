# Request an order review from a canvas app

The app sends two GUIDs to the unbound Dataverse action `smp_SubmitReview`. The
[plug-in](../../DataversePlugin/README.md) reads the order as the initiating user and sends
the verified Dataverse identity to Portaqor. The app needs neither a Portaqor credential nor
a user ID. A returned `Reference` means Portaqor accepted the request. Staff can
[follow the job](../../../docs/guides/operations.md#follow-a-job) for its outcome. The
[sample worker](../../Sample.Host/Integration/OrderReview.cs) checks again that the order
is active and open and that its owner is the initiating, enabled Entra user with read-write
access. It sends a review notice to authorized Order Desk readers following the order.

## Call Dataverse directly

1. Configure the plug-in's synchronous action route. Use an online canvas app in the same
   environment and give each caller permission to execute the action and read their orders.
2. In Power Apps Studio, select **Add data** and add
   [Environment](https://learn.microsoft.com/power-apps/maker/canvas-apps/connections/connection-common-data-service#call-dataverse-actions-directly-in-power-fx).
   Refresh it if the action is missing. In older apps, check that Dataverse actions and
   [formula-level error management](https://learn.microsoft.com/power-platform/power-fx/reference/function-iferror)
   are enabled.
3. Add two classic text inputs named `OrderInput` and `RequestInput`. Set both defaults to
   `""`. Add **Prepare** and **Submit** buttons and a multiline label. Paste the formulas
   below into their properties. The files use English formula separators.

| Control | Property | Formula |
| --- | --- | --- |
| Both inputs and Prepare | DisplayMode | `If(reviewBusy, DisplayMode.Disabled, DisplayMode.Edit)` |
| Both inputs | OnChange | `Set(reviewRequestId, Blank()); Set(reviewMessage, "Select Prepare.")` |
| Prepare | OnSelect | [Prepare.fx](Prepare.fx) |
| Submit | DisplayMode | `If(reviewBusy Or IsBlank(reviewRequestId) Or !IsBlank(reviewReference), DisplayMode.Disabled, DisplayMode.Edit)` |
| Submit | OnSelect | [Submit.fx](Submit.fx) |
| Label | Text | `reviewMessage & If(!IsBlank(reviewRequestId), Char(10) & "Order " & Text(reviewOrderId) & Char(10) & "Request " & Text(reviewRequestId))` |

Enter the row GUID of an open order you own and leave the request box empty. Select **Prepare** once.
Save the displayed order and request IDs, then select **Submit**. If the result is
unconfirmed, check access and connectivity and select **Submit** again. The same pair
goes to Dataverse. **Prepare** with an empty request box creates a new request each time.

The app keeps the prepared pair in memory. To resume after editing either input or closing
the app, sign in as the same user, enter **both** saved IDs, then select **Prepare** and
**Submit**. Check any uncertain outcome before starting a different request for that order.

## Use an instant flow instead

Choose this route when a flow must coordinate the call. Create the flow in the same
environment before adding it to the app.

1. Name the instant cloud flow `SubmitReview`. Use **When Power Apps calls a flow (V2)**.
   Add required Text inputs `OrderId` and `RequestId` in that order.
2. Add **Microsoft Dataverse** → [**Perform an unbound action**](https://learn.microsoft.com/power-automate/dataverse/bound-unbound#unbound-actions).
   Select `smp_SubmitReview`. Map each action input to the trigger input of the same name.
   Preserve both values on retries.
3. After success, add **Respond to a Power App or flow**. Add a Text output named
   `reference` and select the Dataverse step's `Reference` output. Save the flow.
4. On the flow details page, edit **Run only users**, grant run-only access, and set
   the Dataverse connection to [**Provided by run-only user**](https://learn.microsoft.com/power-automate/create-team-flows#share-a-cloud-flow-with-run-only-permissions).
   An embedded connection makes its account the Dataverse caller. The plug-in cannot
   tell that the app intended a different user.
5. In Studio's [Power Automate pane](https://learn.microsoft.com/power-apps/maker/canvas-apps/working-with-flows),
   add the flow and use [SubmitViaFlow.fx](SubmitViaFlow.fx) for **Submit.OnSelect**.
   This replaces the direct call. After changing connections,
   [refresh or re-add the flow](https://learn.microsoft.com/troubleshoot/power-platform/power-automate/flow-creation/known-issues-power-apps-v2-trigger)
   in Studio and save the app.

## Create an order with server-side Power Fx (optional preview)

[Dataverse Functions](https://learn.microsoft.com/power-apps/maker/data-platform/functions-invoke#limitations-with-functions-in-dataverse)
and [low-code plug-ins](https://learn.microsoft.com/power-apps/maker/data-platform/low-code-plug-ins#limitations)
limit nested action calls to Microsoft actions. For an **existing** order, use one of the
routes above. For a **new** order, a server-side function can
[insert the row with Collect](https://learn.microsoft.com/power-apps/maker/data-platform/functions-supported-power-fx)
and the async Dataverse Create step can request the review.

Use a development environment with the [sample schema](../../environment/mirage/model.mjs)
and the plug-in's asynchronous `Create` step on `smp_order`. This step applies to **all**
new orders in that table. The user needs create and read access. Avoid requesting a second
review through the synchronous button for the same creation.
For the sample worker, configure the table so the creator owns the new active order and
`smp_status` defaults to [Open (192350000)](../../Sample.Host/Orders/CloseOrders.cs).

1. In an unmanaged solution, [create a function](https://learn.microsoft.com/power-apps/maker/data-platform/functions-create)
   with schema name `smp_CreateOrder`, string input `OrderNumber` and string output
   `CreatedNumber`. Add the `smp_order` table reference. Use [CreateOrder.fx](CreateOrder.fx)
   as the formula. The sample uses the logical names `smp_order` and `smp_number`. Select the
   corresponding names in the editor if it shows localized display names. The order number
   is a unique key. Adapt the record if your table has additional required columns.
2. Save and test with a new number. To invoke from Canvas, re-add **Environment** and
   use a separate button with the following **OnSelect** formula. Add a classic text
   input named `NumberInput` for the order number.

   ```powerfx
   Set(createdNumber, IfError(Text(Environment.smp_CreateOrder({OrderNumber: NumberInput.Text}).CreatedNumber), ""))
   ```

3. A nonempty `createdNumber` reports the row creation. A blank result is unconfirmed.
   Check the unique order number before retrying. Check Dataverse System Jobs for the
   asynchronous step and Portaqor Jobs for the review. The function returns no Portaqor
   receipt.

## Verify the caller

In a test environment, run the chosen route as two ordinary users. For the button routes,
give both users permission to execute the action but let only the owner read the test order.
Only the owner should receive a reference. Grant the second user read access and retry.
Now both can submit, but the worker should deny the non-owner. Repeat through the flow after
deployment to catch a changed connection. For the Create route, verify the async step
runs as the user who created the row and denies a caller who cannot read it.

From the repository root, `node --test samples/power-platform/canvas/canvas.test.mjs`
checks the formula contracts against the plug-in source and sample schema. It does not
exercise cloud connections or permissions.
