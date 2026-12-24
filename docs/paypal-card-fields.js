// Call after loading the PayPal JS SDK with components=card-fields.
export async function mountPayPalCard(paypal, setup, selectors, complete) {
  if (setup.provider !== "paypal" || setup.action !== "hosted_fields" || !setup.fields.setupToken)
    throw new Error("Expected PayPal card setup");
  const fields = paypal.CardFields({
    createVaultSetupToken: async () => setup.fields.setupToken,
    onApprove: async ({ vaultSetupToken }) => {
      if (vaultSetupToken !== setup.fields.setupToken) throw new Error("Unexpected card setup");
      await complete(setup.orderId);
    }
  });
  if (!fields.isEligible()) throw new Error("Card saving is unavailable");
  await Promise.all([
    fields.NumberField().render(selectors.number),
    fields.ExpiryField().render(selectors.expiry),
    fields.CVVField().render(selectors.cvv)
  ]);
  return () => fields.submit();
}
