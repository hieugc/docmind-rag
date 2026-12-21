import { redirect } from "next/navigation";

export default function NotebooksRedirectPage() {
  redirect("/manage?tab=notebooks");
}
