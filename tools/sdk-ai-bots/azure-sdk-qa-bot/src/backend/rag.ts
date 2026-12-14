import axios from 'axios';
import { logger } from '../logging/logger.js';
import config, { ragApiPaths } from '../config/config.js';
import { TokenCredential } from '@azure/identity';
import type { TeamsMention } from '../common/mentions.js';

export interface RAGOptions {
  endpoint: string;
  accessToken?: string;
}

const LOCAL_HOSTNAMES = new Set(['localhost', '127.0.0.1', '[::1]']);

/**
 * Validate that a backend endpoint uses HTTPS and targets an explicitly allowlisted host
 * before acquiring or attaching a Managed Identity bearer token.
 */
export function validateBackendEndpoint(
  endpoint: string,
  allowedHosts: readonly string[] = config.allowedBackendHosts
): URL {
  let parsed: URL;
  try {
    parsed = new URL(endpoint);
  } catch {
    throw new Error('Invalid backend endpoint URL.');
  }

  if (parsed.username || parsed.password) {
    throw new Error('Backend endpoint URL must not contain embedded credentials.');
  }

  const hostname = parsed.hostname.toLowerCase();
  const isLocalHttp = config.isLocal && parsed.protocol === 'http:' && LOCAL_HOSTNAMES.has(hostname);

  if (parsed.protocol !== 'https:' && !isLocalHttp) {
    throw new Error(`Backend endpoint must use https:// scheme (received "${parsed.protocol}").`);
  }

  if (isLocalHttp) {
    return parsed;
  }

  const normalizedAllowedHosts = allowedHosts.map((h) => h.trim().toLowerCase()).filter(Boolean);
  if (normalizedAllowedHosts.length === 0 || !normalizedAllowedHosts.includes(hostname)) {
    throw new Error(`Backend endpoint host "${parsed.hostname}" is not in the allowed backend hosts list.`);
  }

  return parsed;
}

// Source definitions
export type Source =
  | 'typespec_docs'
  | 'typespec_azure_docs'
  | 'azure_rest_api_specs_docs'
  | 'azure_sdk_for_python_docs'
  | 'azure_sdk_for_python_wiki'
  | 'static_typespec_qa'
  | 'azure_api_guidelines'
  | 'azure_resource_manager_rpc';

// Role definitions
export type Role = 'user' | 'assistant' | 'system';

// Message interface
export interface Message {
  role: Role;
  content: string;
  raw_content?: string;
  user_name?: string;
  user_id?: string;
}

// Reference interface
export interface Reference {
  title: string;
  source: string;
  link: string;
  content: string;
}

// Additional info type definitions
export type AdditionalInfoType = 'link' | 'image';

// Additional info interface
export interface AdditionalInfo {
  type: AdditionalInfoType;
  content: string;
  link: string; // required if type is link
}

// Completion request interface
export interface CompletionRequestPayload {
  tenant_id: string;
  channel_name?: string;
  message: Message;
  with_full_context?: boolean; // default is false
  additional_infos?: AdditionalInfo[];
  conversation_id?: string;
  conversation_type?: string;
  is_direct_mention?: boolean;
}

export type QuestionCategory = 'unknown' | 'branded' | 'unbranded';

// Intension result interface (referenced in CompletionResp)
export interface IntensionResult {
  question: string;
  category: QuestionCategory;
}

export type AspectValue = 'pass' | 'limited' | 'fail' | 'not_applicable';

export interface AspectResult {
  value: AspectValue;
  reason: string;
}

export interface EvidenceAspects {
  support: AspectResult;
  fit: AspectResult;
  source_quality: AspectResult;
  consistency: AspectResult;
  coverage: AspectResult;
}

export type ProvisionalBand = 'High' | 'Medium' | 'Low';

export interface EvidenceAssessment {
  aspects: EvidenceAspects;
  provisional_band: ProvisionalBand | null;
}

// Completion response interface
export interface CompletionResponsePayload {
  id: string;
  answer: string;
  has_result: boolean;
  references?: Reference[];
  full_context?: string;
  intension?: IntensionResult;
  Category?: string;
  ReasoningProgress?: string;
  /** @deprecated Use route_channel_name and route_channel_link instead. */
  route_tenant?: string;
  route_channel_name?: string;
  route_channel_link?: string;
  trace_id?: string;
  assessment?: EvidenceAssessment | null;
  suppress_reply?: boolean;
  mentions?: TeamsMention[] | null;
}

export function isCompletionResponsePayload(
  response: CompletionResponsePayload | RagApiError | undefined
): response is CompletionResponsePayload {
  const completionResponse = response as CompletionResponsePayload | undefined;
  return (
    Boolean(completionResponse) &&
    completionResponse!.id !== undefined &&
    completionResponse!.answer !== undefined
  );
}

export type Reaction = 'good' | 'bad';

// Error Code definitions
export type ErrorCode =
  // Client Error Codes (4xx)
  | 'INVALID_REQUEST'
  | 'MISSING_MESSAGE'
  | 'EMPTY_CONTENT'
  | 'INVALID_TENANT_ID'
  | 'UNAUTHORIZED'
  // Server Error Codes (5xx)
  | 'SERVICE_INIT_FAILURE'
  | 'LLM_SERVICE_FAILURE'
  | 'SEARCH_FAILURE'
  | 'INTERNAL_ERROR';

// Error Category definitions
export type ErrorCategory =
  | 'validation'
  | 'authentication'
  | 'authorization'
  | 'rate_limit'
  | 'service'
  | 'dependency'
  | 'internal';

// API Error interface
export interface RagApiError {
  code: ErrorCode;
  message: string;
  category: ErrorCategory;
}

// Feedback request interface
export interface FeedbackRequestPayload {
  channel_id?: string;
  tenant_id: string;
  conversation_id?: string;
  conversation_type?: 'teams_channel';
  reaction: Reaction;
  comment?: string;
  reasons?: string[];
  link?: string;
  user_name?: string;
}

// TODO: reuse function to post request to RAG backend
export async function getRAGReply(
  payload: CompletionRequestPayload,
  options: RAGOptions,
  meta: object
): Promise<CompletionResponsePayload | RagApiError | undefined> {
  const validatedUrl = validateBackendEndpoint(options.endpoint);
  const targetUrl = `${validatedUrl.origin}${ragApiPaths.completion}`;
  logger.info(
    `Post to get reply from RAG on endpoint ${targetUrl} with tenant ${
      payload.tenant_id
    }`,
    meta
  );
  try {
    logger.info('Sending completion request to RAG', {
      tenantId: payload.tenant_id,
      conversationId: payload.conversation_id,
      conversationType: payload.conversation_type,
      messageLength: payload.message.content?.length ?? 0,
      additionalInfoCount: payload.additional_infos?.length ?? 0,
      meta,
    });
    let headers: Record<string, string> = {
        'Content-Type': 'application/json; charset=utf-8',
    };
    if (options.accessToken) {
        headers['Authorization'] = `Bearer ${options.accessToken}`
    }
    const response = await axios.post(targetUrl, payload, {
      headers: headers,
      maxRedirects: 0,
    });
    if (response.status !== 200) {
      logger.warn(`Failed to fetch data from RAG backend. Status: ${response.status}`, { meta });
      return response.data;
    }
    const responsePayload = isCompletionResponsePayload(response.data) ? response.data : undefined;
    logger.info('Get response from RAG', {
      status: response.status,
      responseId: responsePayload?.id,
      hasResult: responsePayload?.has_result,
      referenceCount: responsePayload?.references?.length ?? 0,
      traceId: responsePayload?.trace_id,
      meta,
    });
    return response.data;
  } catch (error) {
    logger.warn('Failed to get reply from RAG:', {
      error: axios.isAxiosError(error)
        ? { name: error.name, message: error.message, status: error.response?.status }
        : error,
      meta,
    });
    return undefined;
  }
}

export async function sendFeedback(payload: FeedbackRequestPayload, options: RAGOptions, meta: object): Promise<void> {
  const validatedUrl = validateBackendEndpoint(options.endpoint);
  const targetUrl = `${validatedUrl.origin}${ragApiPaths.feedback}`;
  logger.info(
    `Post feedback to RAG on endpoint ${targetUrl} with tenant ${payload.tenant_id}`,
    {
      tenantId: payload.tenant_id,
      conversationId: payload.conversation_id,
      reaction: payload.reaction,
      hasComment: Boolean(payload.comment),
      reasonCount: payload.reasons?.length ?? 0,
      meta,
    }
  );
  try {
    let headers: Record<string, string> = {
        'Content-Type': 'application/json; charset=utf-8',
    };
    if (options.accessToken) {
        headers['Authorization'] = `Bearer ${options.accessToken}`
    }
    const response = await axios.post(targetUrl, payload, {
      headers: headers,
      maxRedirects: 0,
    });
    if (response.status !== 200) {
      logger.warn(`Failed to fetch data from feedback backend. Status: ${response.status}`);
    }
    return;
  } catch (error) {
    logger.warn('Failed to send feedback:', {
      error: axios.isAxiosError(error)
        ? { name: error.name, message: error.message, status: error.response?.status }
        : error,
      meta,
    });
    return;
  }
}
