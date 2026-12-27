document.querySelector("button").addEventListener("click", async () => {
  const answer = await fetch("api/echo?from=page", { method: "POST", body: "hello" });
  document.querySelector("output").textContent = await answer.text();
});
