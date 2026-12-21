import { redirect } from "next/navigation";

export default function EvalRedirectPage() {
  redirect("/manage?tab=eval");
}
