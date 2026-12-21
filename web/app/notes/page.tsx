import { redirect } from "next/navigation";

export default function NotesRedirectPage() {
  redirect("/manage?tab=notes");
}
