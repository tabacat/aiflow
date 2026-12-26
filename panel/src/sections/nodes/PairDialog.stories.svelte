<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import PairDialog from "./PairDialog.svelte";

  const nothing = () => undefined;
  const { Story } = defineMeta({
    title: "Sections/Nodes/Connect a computer",
    component: PairDialog,
    args: { status: "waiting", origin: "https://aiflow.example.com", code: "7KQ2-M9XD-4TRB-W3HE", left: 583, onnew: nothing, onclose: nothing },
  });
</script>

<Story name="Waiting for the computer" />
<Story name="Loading" args={{ status: "loading" }} />
<Story name="Expired" args={{ status: "expired" }} />
<Story name="Error" args={{ status: "failed", error: "Aiflow:PublicOrigin is not set on the server." }} />
